using System.Text;

namespace OtpClipboard.Core;

/// <summary>
/// Represents a single local-bridge OTP ingest request decoded from the UTF-8 key=value wire protocol.
/// </summary>
public sealed record LocalBridgeRequest(string Source, string? Text, string? Code);

/// <summary>
/// Minimal, allocation-bounded UTF-8 key=value wire protocol for the local named-pipe bridge.
/// Uses zero JSON dependencies; values escape backslash, LF, and CR so multi-line SMS text round-trips cleanly.
/// </summary>
public static class LocalBridgeProtocol
{
    public const string DefaultPipeName = "OtpClipboard.Ingest.v1";
    public const int MaxFrameBytes = 16_384;
    public const int MaxSourceLength = 32;
    public const string DefaultSource = "Local Bridge";

    public const string ResponseOk = "OK";
    public const string ResponseDuplicate = "DUPLICATE";
    public const string ResponseNoOtp = "NO_OTP";
    public const string ResponsePaused = "PAUSED";
    public const string ResponseRejected = "REJECTED";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Validates a direct OTP code strictly against <c>^[0-9]{4,8}$</c>.
    /// </summary>
    public static bool IsValidCode(string? code)
    {
        if (code is null || code.Length is < 4 or > 8) return false;
        foreach (char c in code)
        {
            if (c is < '0' or > '9') return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes a bridge source label: strips control characters, trims whitespace,
    /// caps length to <see cref="MaxSourceLength"/>, and falls back to <see cref="DefaultSource"/>.
    /// </summary>
    public static string NormalizeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return DefaultSource;

        var sb = new StringBuilder(Math.Min(source.Length, MaxSourceLength));
        foreach (char c in source)
        {
            if (char.IsControl(c)) continue;
            sb.Append(c);
        }

        string trimmed = sb.ToString().Trim();
        if (trimmed.Length == 0) return DefaultSource;
        if (trimmed.Length > MaxSourceLength)
            trimmed = trimmed[..MaxSourceLength].TrimEnd();

        return trimmed.Length == 0 ? DefaultSource : trimmed;
    }

    /// <summary>
    /// Formats a request as a UTF-8 LF-delimited key=value frame terminated by an empty line (<c>\n\n</c>).
    /// Throws <see cref="ArgumentException"/> if the request is invalid or exceeds <see cref="MaxFrameBytes"/>.
    /// </summary>
    public static string Format(LocalBridgeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool hasValidText = !string.IsNullOrWhiteSpace(request.Text);
        bool hasValidCode = IsValidCode(request.Code);
        if (!hasValidText && !hasValidCode)
            throw new ArgumentException("Request must provide either non-empty text or a valid 4-8 digit code.", nameof(request));
        if (request.Code is not null && !hasValidCode)
            throw new ArgumentException("Code must be 4-8 ASCII digits.", nameof(request));

        var sb = new StringBuilder(256);
        string source = NormalizeSource(request.Source);
        sb.Append("source=").Append(EscapeValue(source)).Append('\n');

        if (hasValidText)
            sb.Append("text=").Append(EscapeValue(request.Text!)).Append('\n');
        if (hasValidCode)
            sb.Append("code=").Append(request.Code!).Append('\n');

        sb.Append('\n');

        string frame = sb.ToString();
        if (StrictUtf8.GetByteCount(frame) > MaxFrameBytes)
            throw new ArgumentException($"Encoded frame exceeds {MaxFrameBytes} bytes.", nameof(request));

        return frame;
    }

    /// <summary>
    /// Encodes a validated request directly to UTF-8 bytes (max <see cref="MaxFrameBytes"/>).
    /// </summary>
    public static byte[] EncodeUtf8(LocalBridgeRequest request) =>
        StrictUtf8.GetBytes(Format(request));

    /// <summary>
    /// Parses a UTF-8 encoded key=value frame into a <see cref="LocalBridgeRequest"/>.
    /// Rejects invalid UTF-8, frames exceeding <see cref="MaxFrameBytes"/>, malformed lines/escapes,
    /// and frames lacking both valid <c>text</c> and valid <c>code</c>.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8Frame, out LocalBridgeRequest? request)
    {
        request = null;
        if (utf8Frame.IsEmpty || utf8Frame.Length > MaxFrameBytes)
            return false;

        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(utf8Frame);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return TryParseCore(decoded, out request);
    }

    /// <summary>
    /// Parses a string key=value frame into a <see cref="LocalBridgeRequest"/>.
    /// Rejects frames whose UTF-8 encoding exceeds <see cref="MaxFrameBytes"/>.
    /// </summary>
    public static bool TryParse(string? frame, out LocalBridgeRequest? request)
    {
        request = null;
        if (string.IsNullOrEmpty(frame))
            return false;
        if (StrictUtf8.GetByteCount(frame) > MaxFrameBytes)
            return false;

        return TryParseCore(frame, out request);
    }

    private static bool TryParseCore(string frame, out LocalBridgeRequest? request)
    {
        request = null;

        string? source = null;
        string? text = null;
        string? code = null;
        bool sawCode = false;

        int index = 0;
        int length = frame.Length;
        while (index < length)
        {
            int nextLf = frame.IndexOf('\n', index);
            int lineEnd = nextLf >= 0 ? nextLf : length;
            int lineLen = lineEnd - index;
            if (lineLen > 0 && frame[lineEnd - 1] == '\r')
                lineLen--;

            ReadOnlySpan<char> line = frame.AsSpan(index, lineLen);
            index = nextLf >= 0 ? nextLf + 1 : length;

            if (line.IsEmpty)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                return false;

            ReadOnlySpan<char> key = line[..eq].Trim();
            ReadOnlySpan<char> rawValue = line[(eq + 1)..];
            if (!TryUnescapeValue(rawValue, out string value))
                return false;

            if (key.Equals("source", StringComparison.OrdinalIgnoreCase))
            {
                source = value;
            }
            else if (key.Equals("text", StringComparison.OrdinalIgnoreCase))
            {
                text = value;
            }
            else if (key.Equals("code", StringComparison.OrdinalIgnoreCase))
            {
                sawCode = true;
                code = value;
            }
            else
            {
                return false;
            }
        }

        bool hasValidText = !string.IsNullOrWhiteSpace(text);
        bool hasValidCode = IsValidCode(code);

        if (!hasValidText && !hasValidCode)
            return false;
        if (sawCode && !hasValidCode)
            return false;

        request = new LocalBridgeRequest(
            Source: NormalizeSource(source),
            Text: hasValidText ? text : null,
            Code: hasValidCode ? code : null);
        return true;
    }

    internal static string EscapeValue(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\':
                    sb.Append(@"\\");
                    break;
                case '\n':
                    sb.Append(@"\n");
                    break;
                case '\r':
                    sb.Append(@"\r");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    internal static bool TryUnescapeValue(ReadOnlySpan<char> escaped, out string result)
    {
        int slash = escaped.IndexOf('\\');
        if (slash < 0)
        {
            result = escaped.ToString();
            return true;
        }

        var sb = new StringBuilder(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            char c = escaped[i];
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }

            if (i + 1 >= escaped.Length)
            {
                result = string.Empty;
                return false;
            }

            char next = escaped[++i];
            switch (next)
            {
                case '\\':
                    sb.Append('\\');
                    break;
                case 'n':
                    sb.Append('\n');
                    break;
                case 'r':
                    sb.Append('\r');
                    break;
                default:
                    result = string.Empty;
                    return false;
            }
        }

        result = sb.ToString();
        return true;
    }
}
