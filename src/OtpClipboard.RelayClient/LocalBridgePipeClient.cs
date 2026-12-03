using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using OtpClipboard.Core;

namespace OtpClipboard.RelayClient;

/// <summary>
/// Writes validated OTP codes directly to the local OtpClipboard named pipe using
/// <see cref="LocalBridgeProtocol"/> in code mode (no subprocess spawn).
/// </summary>
internal sealed class LocalBridgePipeClient
{
    public const int DefaultTimeoutMs = 1500;
    private const int MaxResponseBytes = 64;

    private readonly string _pipeName;
    private readonly int _timeoutMs;

    public LocalBridgePipeClient(string pipeName = LocalBridgeProtocol.DefaultPipeName, int timeoutMs = DefaultTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));

        _pipeName = pipeName.Trim();
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
    }

    public string PipeName => _pipeName;

    public async Task<string?> SendAsync(RelayOtpEvent otpEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(otpEvent);

        byte[] payload = LocalBridgeProtocol.EncodeUtf8(new LocalBridgeRequest(
            Source: otpEvent.Source,
            Text: null,
            Code: otpEvent.Code));

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeoutMs);

            using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous);

            await client.ConnectAsync(_timeoutMs, timeoutCts.Token).ConfigureAwait(false);
            await client.WriteAsync(payload, timeoutCts.Token).ConfigureAwait(false);
            await client.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            return await ReadResponseLineAsync(client, timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static async Task<string?> ReadResponseLineAsync(NamedPipeClientStream client, CancellationToken token)
    {
        byte[] buffer = new byte[MaxResponseBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await client.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, total);
            if (newline >= 0)
            {
                total = newline;
                break;
            }
        }

        return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total).Trim();
    }
}
