using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace OtpClipboard.RelayClient;

internal enum RelayStopReason
{
    Cancelled,
    Unauthorized,
}

/// <summary>
/// Connects to <c>&lt;url&gt;/api/stream</c> via SSE with a per-line 40 s read timeout
/// (detecting silent VPN/sleep drops after missing the server's 25 s keepalive),
/// jittered exponential backoff reconnect (1 s -&gt; 15 s), zero replay, and immediate stop on HTTP 401/403.
/// </summary>
internal sealed class RelayStreamClient
{
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultStableStreamDuration = TimeSpan.FromSeconds(10);

    private readonly Uri _streamUri;
    private readonly string _token;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _readTimeout;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _initialBackoff;
    private readonly TimeSpan _maxBackoff;
    private readonly TimeSpan _stableStreamDuration;
    private readonly Action<string>? _log;
    private readonly SessionLockGate? _lockGate;

    public RelayStreamClient(
        string baseUrl,
        string token,
        HttpClient? httpClient = null,
        TimeSpan? readTimeout = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? initialBackoff = null,
        TimeSpan? maxBackoff = null,
        Action<string>? log = null,
        SessionLockGate? lockGate = null,
        TimeSpan? stableStreamDuration = null)
    {
        if (!RelayCredentialStore.TryNormalizeBaseUrl(baseUrl, out string? normalizedBase))
            throw new ArgumentException("Base URL must be an absolute https:// address (or http:// loopback).", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Token must not be empty.", nameof(token));

        _streamUri = new Uri(normalizedBase + "/api/stream", UriKind.Absolute);
        _token = token.Trim();
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _readTimeout = readTimeout ?? DefaultReadTimeout;
        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _initialBackoff = initialBackoff ?? DefaultInitialBackoff;
        _maxBackoff = maxBackoff ?? DefaultMaxBackoff;
        _stableStreamDuration = stableStreamDuration ?? DefaultStableStreamDuration;
        _log = log;
        _lockGate = lockGate;
    }

    public Uri StreamUri => _streamUri;

    public static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public async Task<RelayStopReason> RunAsync(
        Func<RelayOtpEvent, CancellationToken, Task> onOtpEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onOtpEvent);

        var parser = new SseEventParser();
        int consecutiveFailures = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_lockGate is not null && _lockGate.IsLocked)
                {
                    _log?.Invoke("Session locked; pausing relay stream until unlock.");
                    try
                    {
                        await _lockGate.WaitUntilUnlockedAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return RelayStopReason.Cancelled;
                    }
                    _log?.Invoke("Session unlocked; reconnecting to relay.");
                    consecutiveFailures = 0;
                    continue;
                }

                parser.Reset();
                long streamStartedAt = 0;
                bool streamStable = false;
                CancellationToken lockToken = _lockGate?.LockToken ?? CancellationToken.None;
                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lockToken);
                CancellationToken activeToken = streamCts.Token;

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, _streamUri);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(activeToken);
                    connectCts.CancelAfter(_connectTimeout);

                    using HttpResponseMessage response = await _httpClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token)
                        .ConfigureAwait(false);

                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        _log?.Invoke(
                            $"Authentication failed (HTTP {(int)response.StatusCode}): relay token is invalid or revoked. " +
                            "Save a new token with --save-token and restart.");
                        return RelayStopReason.Unauthorized;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        _log?.Invoke($"Relay returned HTTP {(int)response.StatusCode}; reconnecting...");
                    }
                    else
                    {
                        streamStartedAt = Stopwatch.GetTimestamp();
                        _log?.Invoke($"Connected to {_streamUri}.");

                        await using Stream stream = await response.Content
                            .ReadAsStreamAsync(activeToken)
                            .ConfigureAwait(false);
                        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

                        while (!activeToken.IsCancellationRequested)
                        {
                            using var lineCts = CancellationTokenSource.CreateLinkedTokenSource(activeToken);
                            lineCts.CancelAfter(_readTimeout);

                            string? line;
                            try
                            {
                                line = await reader.ReadLineAsync(lineCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!activeToken.IsCancellationRequested)
                            {
                                _log?.Invoke($"Relay stream idle for {(int)_readTimeout.TotalSeconds}s (missed keepalive); reconnecting...");
                                break;
                            }

                            if (line is null)
                            {
                                _log?.Invoke("Relay stream closed by server; reconnecting...");
                                break;
                            }

                            if (parser.FeedLine(line, out RelayOtpEvent? otpEvent) && otpEvent is not null)
                            {
                                await onOtpEvent(otpEvent, activeToken).ConfigureAwait(false);
                            }
                        }

                        if (Stopwatch.GetElapsedTime(streamStartedAt) >= _stableStreamDuration)
                        {
                            streamStable = true;
                            consecutiveFailures = 0;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return RelayStopReason.Cancelled;
                }
                catch (OperationCanceledException) when (lockToken.IsCancellationRequested)
                {
                    continue;
                }
                catch (OperationCanceledException)
                {
                    _log?.Invoke("Timed out connecting to relay; reconnecting...");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    if (lockToken.IsCancellationRequested)
                        continue;
                    _log?.Invoke($"Relay connection error ({ex.GetType().Name}); reconnecting...");
                }

                if (cancellationToken.IsCancellationRequested)
                    return RelayStopReason.Cancelled;
                if (_lockGate is not null && _lockGate.IsLocked)
                    continue;

                TimeSpan delay = ComputeBackoffDelay(streamStable ? 0 : consecutiveFailures);
                consecutiveFailures++;

                try
                {
                    await Task.Delay(delay, activeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return RelayStopReason.Cancelled;
                }
                catch (OperationCanceledException) when (lockToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            return RelayStopReason.Cancelled;
        }
        finally
        {
            if (_ownsHttpClient)
                _httpClient.Dispose();
        }
    }

    internal TimeSpan ComputeBackoffDelay(int attempt)
    {
        double baseMs = _initialBackoff.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 10));
        double cappedMs = Math.Min(baseMs, _maxBackoff.TotalMilliseconds);
        // Apply +/- 20% jitter so reconnecting clients do not synchronize.
        double jitterFactor = 0.8 + (Random.Shared.NextDouble() * 0.4);
        double finalMs = Math.Clamp(cappedMs * jitterFactor, 1, _maxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(finalMs);
    }
}
