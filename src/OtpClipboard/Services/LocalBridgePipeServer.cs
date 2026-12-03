using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OtpClipboard.Core;

namespace OtpClipboard.Services;

/// <summary>
/// Hardened local-only Windows named-pipe server for receiving OTPs from external bridge scripts
/// (e.g. iOS Shortcuts webhooks, self-hosted ntfy subscribers, Android forwarders).
/// Uses an explicit PipeSecurity ACL (current user Allow + NetworkSid Deny), a 1s read timeout,
/// a hard 16 KiB frame cap, and zero disk writes.
/// </summary>
public sealed class LocalBridgePipeServer : IDisposable
{
    public const int MaxServerInstances = 4;
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(1);

    private readonly string _pipeName;
    private readonly Func<LocalBridgeRequest, CancellationToken, Task<string>> _handler;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private SemaphoreSlim? _slots;
    private Task? _acceptLoop;
    private bool _disposed;

    public LocalBridgePipeServer(
        Func<LocalBridgeRequest, CancellationToken, Task<string>> handler,
        string pipeName = LocalBridgeProtocol.DefaultPipeName)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));

        _handler = handler;
        _pipeName = pipeName.Trim();
    }

    public string PipeName => _pipeName;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _cts is not null && !_cts.IsCancellationRequested;
            }
        }
    }

    /// <summary>
    /// Builds an explicit PipeSecurity ACL granting ReadWrite to the current Windows user SID
    /// (avoiding UAC Medium-vs-High Owner mismatches) and explicitly denying NetworkSid
    /// (blocking remote SMB named-pipe connections even as the same user).
    /// </summary>
    internal static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            SecurityIdentifier userSid = identity.User
                ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");

            // Order matters in ACL evaluation, and on Windows an explicit NetworkSid Deny
            // blocks remote SMB connections while allowing local same-user processes.
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny));

            security.AddAccessRule(new PipeAccessRule(
                userSid,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
        }

        return security;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cts is not null) return;

            var cts = new CancellationTokenSource();
            var slots = new SemaphoreSlim(MaxServerInstances, MaxServerInstances);
            NamedPipeServerStream? firstPipe = null;
            bool slotAcquired = false;

            try
            {
                firstPipe = CreateServerStream();
                slots.Wait();
                slotAcquired = true;
                NamedPipeServerStream initialPipe = firstPipe;
                firstPipe = null;
                slotAcquired = false;
                _cts = cts;
                _slots = slots;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(initialPipe, slots, cts.Token));
            }
            catch
            {
                firstPipe?.Dispose();
                if (slotAcquired) slots.Release();
                slots.Dispose();
                cts.Dispose();
                throw;
            }
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? acceptLoop;
        SemaphoreSlim? slots;

        lock (_gate)
        {
            cts = _cts;
            acceptLoop = _acceptLoop;
            slots = _slots;
            _cts = null;
            _acceptLoop = null;
            _slots = null;
        }

        if (cts is null) return;

        try { cts.Cancel(); } catch { }

        if (acceptLoop is not null)
        {
            try { acceptLoop.Wait(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        cts.Dispose();
        if (slots is not null)
        {
            // Dispose slots only if the accept loop finished; otherwise let in-flight handlers finish cleanly.
            if (acceptLoop is null || acceptLoop.IsCompleted)
            {
                try { slots.Dispose(); } catch { }
            }
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        PipeSecurity security = CreatePipeSecurity();
        return NamedPipeServerStreamAcl.Create(
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: MaxServerInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: security);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream initialPipe, SemaphoreSlim slots, CancellationToken token)
    {
        NamedPipeServerStream? pipe = initialPipe;
        bool hasSlot = true;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (pipe is null)
                {
                    await slots.WaitAsync(token).ConfigureAwait(false);
                    hasSlot = true;
                    pipe = CreateServerStream();
                }

                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);

                NamedPipeServerStream connected = pipe;
                pipe = null;
                hasSlot = false;

                _ = Task.Run(() => HandleClientAsync(connected, slots, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Local bridge pipe accept loop", ex);
        }
        finally
        {
            pipe?.Dispose();
            if (hasSlot)
            {
                try { slots.Release(); } catch { }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, SemaphoreSlim slots, CancellationToken serverToken)
    {
        byte[] buffer = new byte[LocalBridgeProtocol.MaxFrameBytes + 1];
        try
        {
            int total = 0;
            bool oversized = false;
            bool timedOut = false;

            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                readCts.CancelAfter(ReadTimeout);
                try
                {
                    while (total < buffer.Length)
                    {
                        int read = await pipe.ReadAsync(buffer.AsMemory(total, buffer.Length - total), readCts.Token)
                            .ConfigureAwait(false);
                        if (read == 0)
                            break;

                        total += read;
                        if (total > LocalBridgeProtocol.MaxFrameBytes)
                        {
                            oversized = true;
                            break;
                        }

                        if (HasFrameTerminator(buffer.AsSpan(0, total)))
                            break;
                    }
                }
                catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
                {
                    timedOut = true;
                }
            }

            if (serverToken.IsCancellationRequested)
                return;

            string response;
            if (timedOut || oversized)
            {
                response = LocalBridgeProtocol.ResponseRejected;
            }
            else if (!LocalBridgeProtocol.TryParse(buffer.AsSpan(0, total), out LocalBridgeRequest? request) ||
                     request is null)
            {
                response = LocalBridgeProtocol.ResponseRejected;
            }
            else
            {
                try
                {
                    response = await _handler(request, serverToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    BackgroundWork.Report("Local bridge ingest", ex);
                    response = LocalBridgeProtocol.ResponseRejected;
                }
            }

            byte[] responseBytes = Encoding.UTF8.GetBytes(response + "\n");
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            writeCts.CancelAfter(WriteTimeout);
                try
                {
                    await pipe.WriteAsync(responseBytes, writeCts.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            pipe.Dispose();
            try { slots.Release(); } catch { }
        }
    }

    private static bool HasFrameTerminator(ReadOnlySpan<byte> data) =>
        data.IndexOf("\n\n"u8) >= 0 || data.IndexOf("\r\n\r\n"u8) >= 0;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }
}
