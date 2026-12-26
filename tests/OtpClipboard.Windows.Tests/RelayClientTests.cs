using System.Net;
using System.Net.Sockets;
using System.Text;
using OtpClipboard.Core;
using OtpClipboard.RelayClient;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

[Collection("WindowsClipboard")]
public class RelayClientTests
{
    [Fact]
    public void SseParserHandlesKeepaliveAndMultiLineOtpEvents()
    {
        var parser = new SseEventParser();

        Assert.False(parser.FeedLine(": keepalive", out RelayOtpEvent? evt));
        Assert.Null(evt);
        Assert.False(parser.FeedLine(string.Empty, out evt));
        Assert.Null(evt);

        Assert.False(parser.FeedLine("event: otp", out evt));
        Assert.False(parser.FeedLine("data: code=482910", out evt));
        Assert.False(parser.FeedLine("data: source=iPhone", out evt));
        Assert.True(parser.FeedLine(string.Empty, out evt));

        Assert.NotNull(evt);
        Assert.Equal("482910", evt.Code);
        Assert.Equal("iPhone", evt.Source);

        // Next event defaults source to "Relay" when omitted and handles trailing CR.
        Assert.False(parser.FeedLine("event: otp\r", out evt));
        Assert.False(parser.FeedLine("data: code=1234\r", out evt));
        Assert.True(parser.FeedLine("\r", out evt));
        Assert.NotNull(evt);
        Assert.Equal("1234", evt.Code);
        Assert.Equal(SseEventParser.DefaultSource, evt.Source);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("123456789")]
    [InlineData("12ab56")]
    [InlineData("482 910")]
    [InlineData("")]
    public void SseParserRejectsInvalidOrNonDigitCodes(string badCode)
    {
        var parser = new SseEventParser();
        Assert.False(parser.FeedLine("event: otp", out _));
        Assert.False(parser.FeedLine($"data: code={badCode}", out _));
        Assert.False(parser.FeedLine("data: source=iPhone", out _));
        Assert.False(parser.FeedLine(string.Empty, out RelayOtpEvent? evt));
        Assert.Null(evt);
    }

    [Fact]
    public void SseParserIgnoresNonOtpEventsAndResetsStateBetweenEvents()
    {
        var parser = new SseEventParser();

        Assert.False(parser.FeedLine("event: ping", out _));
        Assert.False(parser.FeedLine("data: code=482910", out _));
        Assert.False(parser.FeedLine("data: source=iPhone", out _));
        Assert.False(parser.FeedLine(string.Empty, out RelayOtpEvent? evt));
        Assert.Null(evt);

        // Previous data must not leak into a subsequent otp event missing code.
        Assert.False(parser.FeedLine("event: otp", out _));
        Assert.False(parser.FeedLine("data: source=Other", out _));
        Assert.False(parser.FeedLine(string.Empty, out evt));
        Assert.Null(evt);
    }

    [Fact]
    public void DpapiTokenAndUrlStoreRoundTripsInTempDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "OtpClipboard.RelayTests." + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RelayCredentialStore(tempDir);
            Assert.False(store.TryLoadToken(out _));
            Assert.False(store.TryLoadUrl(out _));

            const string secretToken = "tok_test_9f8e7d6c5b4a3210";
            store.SaveToken(secretToken);
            store.SaveUrl("https://relay.example.invalid/");

            Assert.True(File.Exists(store.TokenPath));
            Assert.True(File.Exists(store.ConfigPath));

            // Token on disk must be DPAPI ciphertext, never plaintext.
            byte[] rawTokenBytes = File.ReadAllBytes(store.TokenPath);
            Assert.DoesNotContain(secretToken, Encoding.UTF8.GetString(rawTokenBytes), StringComparison.Ordinal);

            Assert.True(store.TryLoadToken(out string? loadedToken));
            Assert.Equal(secretToken, loadedToken);

            Assert.True(store.TryLoadUrl(out string? loadedUrl));
            Assert.Equal("https://relay.example.invalid", loadedUrl);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void LoopbackSseEndToEndCopiesToPrivateClipboardAndReconnectsAfterDrop()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                string pipeName = "OtpClipboard.Test.RelayE2E." + Guid.NewGuid().ToString("N");
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard, pipeName);
                monitor.Preferences.ShowPopup = true;

                var copiedEvents = new List<(string Code, string Source)>();
                monitor.CodeCopied += (code, source) => copiedEvents.Add((code, source));

                Task testWork = Task.Run(async () =>
                {
                    dispatcher.Send(_ =>
                    {
                        monitor.Preferences.ConsentConfirmed = true;
                        monitor.Preferences.WatchPhone = false;
                        monitor.Preferences.AllowLocalBridgePipe = true;
                        monitor.RefreshAccess();
                    }, null);
                    Assert.True(monitor.IsLocalBridgeRunning);

                    const string expectedToken = "relay-read-token-e2e";
                    int connectionCount = 0;
                    var secondEventDelivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                    await using var server = new LoopbackSseServer(async (ctx, ct) =>
                    {
                        int attempt = Interlocked.Increment(ref connectionCount);
                        Assert.Equal("/api/stream", ctx.Path);
                        Assert.Equal($"Bearer {expectedToken}", ctx.Authorization);
                        Assert.Contains("text/event-stream", ctx.Accept ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                        if (attempt == 1)
                        {
                            await ctx.WriteHeadersAsync(200, "OK", "text/event-stream", ct);
                            await ctx.WriteChunkAsync(": keepalive\n\n", ct);
                            await ctx.WriteChunkAsync("event: otp\ndata: code=482910\ndata: source=iPhone\n\n", ct);
                            // Drop connection immediately to verify automatic reconnect with zero replay.
                        }
                        else
                        {
                            await ctx.WriteHeadersAsync(200, "OK", "text/event-stream", ct);
                            await ctx.WriteChunkAsync("event: otp\ndata: code=739204\ndata: source=iPad\n\n", ct);
                            try
                            {
                                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                        }
                    });

                    var pipeClient = new LocalBridgePipeClient(pipeName);
                    var streamClient = new RelayStreamClient(
                        baseUrl: server.BaseUrl,
                        token: expectedToken,
                        readTimeout: TimeSpan.FromSeconds(5),
                        initialBackoff: TimeSpan.FromMilliseconds(50),
                        maxBackoff: TimeSpan.FromMilliseconds(150));

                    using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var responses = new List<string?>();

                    Task<RelayStopReason> runTask = streamClient.RunAsync(async (otpEvent, ct) =>
                    {
                        string? resp = await pipeClient.SendAsync(otpEvent, ct);
                        responses.Add(resp);
                        if (otpEvent.Code == "739204")
                        {
                            secondEventDelivered.TrySetResult(true);
                            runCts.Cancel();
                        }
                    }, runCts.Token);

                    Assert.True(await secondEventDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                    RelayStopReason stopReason = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(RelayStopReason.Cancelled, stopReason);

                    Assert.True(connectionCount >= 2, $"Expected reconnect after server drop, saw {connectionCount} connections.");
                    Assert.Equal(2, responses.Count);
                    Assert.All(responses, r => Assert.Equal(LocalBridgeProtocol.ResponseOk, r));

                    Assert.Equal("739204", monitor.LastCopiedCode);
                    Assert.Equal("Bridge", monitor.LastCopyTrigger);
                    Assert.True(clipboard.LastCopyDisallowedHistory);
                    Assert.True(clipboard.LastCopyDisallowedRoaming);
                });

                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!testWork.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (Desktop.NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Desktop.NativeMethods.PM_REMOVE))
                    {
                        Desktop.NativeMethods.TranslateMessage(ref msg);
                        Desktop.NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(10);
                }

                dispatcher.Drain();
                Assert.True(testWork.IsCompleted, "Relay E2E test timed out.");
                testWork.GetAwaiter().GetResult();

                Assert.Contains(("482910", "iPhone (Bridge)"), copiedEvents);
                Assert.Contains(("739204", "iPad (Bridge)"), copiedEvents);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(25)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public async Task StreamClientStopsImmediatelyOn401WithoutReconnecting()
    {
        int requestCount = 0;
        var logs = new List<string>();

        await using var server = new LoopbackSseServer(async (ctx, ct) =>
        {
            Interlocked.Increment(ref requestCount);
            await ctx.WriteHeadersAsync(401, "Unauthorized", "text/plain", ct);
            await ctx.WriteChunkAsync("revoked\n", ct);
        });

        var client = new RelayStreamClient(
            baseUrl: server.BaseUrl,
            token: "revoked-token",
            readTimeout: TimeSpan.FromSeconds(5),
            initialBackoff: TimeSpan.FromMilliseconds(20),
            maxBackoff: TimeSpan.FromMilliseconds(50),
            log: msg => logs.Add(msg));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        RelayStopReason reason = await client.RunAsync((_, _) => Task.CompletedTask, cts.Token);

        Assert.Equal(RelayStopReason.Unauthorized, reason);
        Assert.Equal(1, requestCount);
        Assert.Contains(logs, l => l.Contains("401", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StreamClientDisconnectsOnSessionLockAndReconnectsOnUnlock()
    {
        int connectionCount = 0;
        var firstReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedCodes = new List<string>();

        await using var server = new LoopbackSseServer(async (ctx, ct) =>
        {
            int attempt = Interlocked.Increment(ref connectionCount);
            await ctx.WriteHeadersAsync(200, "OK", "text/event-stream", ct);
            if (attempt == 1)
            {
                await ctx.WriteChunkAsync("event: otp\ndata: code=111222\ndata: source=iPhone\n\n", ct);
                try
                {
                    // Wait until client disconnects on lock (detected via write/read EOF).
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(50, ct);
                        await ctx.WriteChunkAsync(": keepalive\n\n", ct);
                    }
                }
                catch (Exception)
                {
                    firstClosed.TrySetResult(true);
                }
            }
            else
            {
                await ctx.WriteChunkAsync("event: otp\ndata: code=333444\ndata: source=iPhone\n\n", ct);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                }
            }
        });

        using var lockGate = new SessionLockGate();
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new RelayStreamClient(
            baseUrl: server.BaseUrl,
            token: "lock-test-token",
            readTimeout: TimeSpan.FromSeconds(5),
            initialBackoff: TimeSpan.FromMilliseconds(50),
            maxBackoff: TimeSpan.FromMilliseconds(150),
            lockGate: lockGate);

        Task<RelayStopReason> runTask = client.RunAsync((evt, _) =>
        {
            receivedCodes.Add(evt.Code);
            if (evt.Code == "111222")
                firstReceived.TrySetResult(true);
            if (evt.Code == "333444")
            {
                secondReceived.TrySetResult(true);
                runCts.Cancel();
            }
            return Task.CompletedTask;
        }, runCts.Token);

        Assert.True(await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Lock session -> active SSE connection must close promptly and stay disconnected.
        lockGate.SetLocked(true);
        Assert.True(await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref connectionCount));

        // Unlock session -> reconnects immediately and receives the next OTP.
        lockGate.SetLocked(false);
        Assert.True(await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RelayStopReason.Cancelled, await runTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "111222", "333444" }, receivedCodes);
    }

    [Theory]
    [InlineData("https://relay.example.com/otp", true)]
    [InlineData("http://127.0.0.1:8080/otp", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://relay.example.com/otp", false)]
    [InlineData("http://192.168.1.10:8080/otp", false)]
    public void RelayUrlValidatorRequiresHttpsForRemoteHosts(string url, bool expected)
    {
        Assert.Equal(expected, RelayCredentialStore.TryNormalizeBaseUrl(url, out _));
    }

    [Fact]
    public void WtsInfoExParserReadsSessionFlagsAtOffset16NotSessionStateAtOffset12()
    {
        // Active unlocked console session: Level=1, Reserved=0, SessionId=3, SessionState=0 (WTSActive), SessionFlags=1 (Unlocked)
        byte[] unlocked = new byte[20];
        BitConverter.TryWriteBytes(unlocked.AsSpan(0, 4), 1);
        BitConverter.TryWriteBytes(unlocked.AsSpan(8, 4), 3);
        BitConverter.TryWriteBytes(unlocked.AsSpan(12, 4), 0);
        BitConverter.TryWriteBytes(unlocked.AsSpan(16, 4), 1);
        Assert.False(SessionLockMonitor.ParseSessionLocked(unlocked));

        // Locked session: Level=1, SessionState=0, SessionFlags=0 (WTS_SESSIONSTATE_LOCK)
        byte[] locked = new byte[20];
        BitConverter.TryWriteBytes(locked.AsSpan(0, 4), 1);
        BitConverter.TryWriteBytes(locked.AsSpan(8, 4), 3);
        BitConverter.TryWriteBytes(locked.AsSpan(12, 4), 0);
        BitConverter.TryWriteBytes(locked.AsSpan(16, 4), 0);
        Assert.True(SessionLockMonitor.ParseSessionLocked(locked));

        // Both WTSINFOEXW readers must agree on the live session state.
        Assert.Equal(
            Desktop.NativeMethods.IsCurrentSessionLocked(),
            SessionLockMonitor.IsCurrentSessionLocked());
    }

    private sealed class LoopbackSseServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<SseConnectionContext, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public LoopbackSseServer(Func<SseConnectionContext, CancellationToken, Task> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public string BaseUrl { get; }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    await using NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

                    string? requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(requestLine))
                        return;

                    string[] parts = requestLine.Split(' ');
                    string path = parts.Length >= 2 ? parts[1] : string.Empty;

                    string? authorization = null;
                    string? accept = null;
                    while (true)
                    {
                        string? headerLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(headerLine))
                            break;

                        int colon = headerLine.IndexOf(':');
                        if (colon <= 0)
                            continue;

                        string name = headerLine[..colon].Trim();
                        string value = headerLine[(colon + 1)..].Trim();
                        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                            authorization = value;
                        else if (name.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                            accept = value;
                    }

                    var context = new SseConnectionContext(stream, path, authorization, accept);
                    await _handler(context, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class SseConnectionContext
    {
        private readonly NetworkStream _stream;

        public SseConnectionContext(NetworkStream stream, string path, string? authorization, string? accept)
        {
            _stream = stream;
            Path = path;
            Authorization = authorization;
            Accept = accept;
        }

        public string Path { get; }
        public string? Authorization { get; }
        public string? Accept { get; }

        public async Task WriteHeadersAsync(int statusCode, string reasonPhrase, string contentType, CancellationToken ct)
        {
            string headers =
                $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                "Cache-Control: no-cache\r\n" +
                "Connection: close\r\n" +
                "\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(headers);
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async Task WriteChunkAsync(string text, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
