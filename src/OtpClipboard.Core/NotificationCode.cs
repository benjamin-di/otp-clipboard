using System.Globalization;

namespace OtpClipboard.Core;

public sealed class NotificationCode(
    string code,
    DateTimeOffset? receivedAt,
    string source = "Phone Link",
    bool bypassUnlockGate = false)
{
    public string Source { get; } = source;
    public string Code { get; } = code;
    public DateTimeOffset? ReceivedAt { get; } = receivedAt;
    public bool BypassUnlockGate { get; } = bypassUnlockGate;

    // Phone Link exposes a single accessible label: source/title, body, local timestamp.
    // Realized rows are in display order (newest first within each group).
    public static NotificationCode? FromPhoneLinkRow(string label, CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > OtpParser.MaxInputLength) return null;
        string[] fields = label.Split("  ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0) return null;

        string last = fields[^1].Replace("\u200e", "").Replace("\u200f", "")
            .Replace(" at ", " ", StringComparison.OrdinalIgnoreCase);
        DateTimeOffset? received = null;
        int end = fields.Length;
        if (end > 1 && last.Contains(culture.DateTimeFormat.TimeSeparator) &&
            DateTimeOffset.TryParse(last, culture, DateTimeStyles.AllowWhiteSpaces, out var timestamp))
        {
            received = timestamp;
            end--;
        }

        // Ignore numbers in the app/sender header when the card has a separate body.
        int start = end > 1 ? 1 : 0;
        string? code = OtpParser.Extract(string.Join(" ", fields, start, end - start));
        return code is null ? null : new NotificationCode(code, received);
    }

    public static NotificationCode? NewestVisible(IReadOnlyList<string> rows, CultureInfo culture)
    {
        NotificationCode? newest = null;
        foreach (string row in rows)
            newest = Newest(newest, FromPhoneLinkRow(row, culture));
        return newest;
    }

    public static NotificationCode? Newest(NotificationCode? first, NotificationCode? next)
    {
        if (first is null) return next;
        if (next?.ReceivedAt is { } time && (first.ReceivedAt is null || time > first.ReceivedAt))
            return next;
        return first;
    }
}
