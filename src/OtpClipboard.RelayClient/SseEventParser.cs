using OtpClipboard.Core;

namespace OtpClipboard.RelayClient;

/// <summary>
/// Represents a validated OTP event received from the relay SSE stream.
/// </summary>
internal sealed record RelayOtpEvent(string Code, string Source);

/// <summary>
/// Pure, line-oriented Server-Sent Events parser for the relay wire contract:
/// <code>
/// : keepalive
///
/// event: otp
/// data: code=482910
/// data: source=iPhone
///
/// </code>
/// Ignores SSE comments and non-otp events, and strictly validates codes against <c>^[0-9]{4,8}$</c>.
/// </summary>
internal sealed class SseEventParser
{
    public const string DefaultSource = "Relay";

    private string? _eventName;
    private string? _code;
    private string? _source;

    /// <summary>
    /// Feeds a single line (without trailing LF/CRLF) into the parser.
    /// Returns <see langword="true"/> when an empty line dispatches a valid <c>otp</c> event.
    /// </summary>
    public bool FeedLine(string line, out RelayOtpEvent? otpEvent)
    {
        otpEvent = null;
        if (line is null)
            return false;

        string trimmedCr = line.EndsWith('\r') ? line[..^1] : line;

        if (trimmedCr.Length == 0)
        {
            return TryDispatch(out otpEvent);
        }

        // SSE comment line (e.g. ": keepalive")
        if (trimmedCr[0] == ':')
            return false;

        int colon = trimmedCr.IndexOf(':');
        string field;
        string value;
        if (colon < 0)
        {
            field = trimmedCr;
            value = string.Empty;
        }
        else
        {
            field = trimmedCr[..colon];
            int valueStart = colon + 1;
            if (valueStart < trimmedCr.Length && trimmedCr[valueStart] == ' ')
                valueStart++;
            value = trimmedCr[valueStart..];
        }

        if (field.Equals("event", StringComparison.Ordinal))
        {
            _eventName = value;
        }
        else if (field.Equals("data", StringComparison.Ordinal))
        {
            ParseDataLine(value);
        }

        return false;
    }

    /// <summary>
    /// Clears any buffered partial event state (called on reconnect).
    /// </summary>
    public void Reset()
    {
        _eventName = null;
        _code = null;
        _source = null;
    }

    private void ParseDataLine(string data)
    {
        int eq = data.IndexOf('=');
        if (eq <= 0)
            return;

        ReadOnlySpan<char> key = data.AsSpan(0, eq);
        string val = data[(eq + 1)..];

        if (key.Equals("code", StringComparison.Ordinal))
        {
            _code = val;
        }
        else if (key.Equals("source", StringComparison.Ordinal))
        {
            _source = val;
        }
    }

    private bool TryDispatch(out RelayOtpEvent? otpEvent)
    {
        string? eventName = _eventName;
        string? code = _code;
        string? source = _source;
        Reset();

        if (!string.Equals(eventName, "otp", StringComparison.Ordinal))
        {
            otpEvent = null;
            return false;
        }

        if (!LocalBridgeProtocol.IsValidCode(code))
        {
            otpEvent = null;
            return false;
        }

        string normalizedSource = string.IsNullOrWhiteSpace(source)
            ? DefaultSource
            : LocalBridgeProtocol.NormalizeSource(source);

        otpEvent = new RelayOtpEvent(code!, normalizedSource);
        return true;
    }
}
