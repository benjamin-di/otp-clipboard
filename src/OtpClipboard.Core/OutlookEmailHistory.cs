using System.Security.Cryptography;
using System.Text;

namespace OtpClipboard.Core;

/// <summary>
/// Ephemeral in-memory snapshot of a recently received local Outlook email.
/// Never persisted to disk or written to logs.
/// </summary>
public sealed record OutlookEmailMessage(
    string EntryId,
    DateTimeOffset ReceivedAt,
    string Subject,
    string Body);

/// <summary>
/// Owned by one monitoring session. Tracks SHA-256 digests of seen Outlook EntryIDs
/// so existing inbox emails are seeded without copying and newly arrived OTP emails
/// are surfaced once with <see cref="NotificationCode.BypassUnlockGate"/> enabled.
/// </summary>
public sealed class OutlookEmailHistory(DateTimeOffset startedAt)
{
    public const int SeenCapacity = 512;
    public static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultManualScanMaxAge = TimeSpan.FromMinutes(15);

    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private bool _seeded;

    /// <summary>
    /// Observes the current top-N Inbox messages from local Outlook.
    /// <see langword="null"/> means Outlook was unavailable; an empty list is a valid baseline.
    /// </summary>
    public NotificationCode? Observe(IReadOnlyList<OutlookEmailMessage>? messages)
    {
        if (messages is null) return null;

        NotificationCode? newest = null;
        foreach (OutlookEmailMessage message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.EntryId)) continue;
            if (!Remember(message.EntryId) || !_seeded) continue;
            if (startedAt - message.ReceivedAt > ClockSkewTolerance) continue;

            string? code = OtpParser.ExtractFromEmail(message.Subject, message.Body);
            if (code is null) continue;

            var candidate = new NotificationCode(
                code,
                message.ReceivedAt,
                NotificationSource.OutlookDisplayName,
                bypassUnlockGate: true);
            newest = NotificationCode.Newest(newest, candidate);
        }

        _seeded = true;
        return newest;
    }

    /// <summary>
    /// Finds the newest OTP email within <paramref name="maxAge"/> for manual scans,
    /// without mutating automatic-monitoring seen state.
    /// </summary>
    public static NotificationCode? NewestVisible(
        IReadOnlyList<OutlookEmailMessage>? messages,
        DateTimeOffset now,
        TimeSpan? maxAge = null)
    {
        if (messages is null || messages.Count == 0) return null;
        TimeSpan resolvedMaxAge = maxAge ?? DefaultManualScanMaxAge;
        NotificationCode? newest = null;

        foreach (OutlookEmailMessage message in messages)
        {
            if (now - message.ReceivedAt > resolvedMaxAge) continue;
            string? code = OtpParser.ExtractFromEmail(message.Subject, message.Body);
            if (code is null) continue;

            var candidate = new NotificationCode(
                code,
                message.ReceivedAt,
                NotificationSource.OutlookDisplayName,
                bypassUnlockGate: true);
            newest = NotificationCode.Newest(newest, candidate);
        }

        return newest;
    }

    private bool Remember(string entryId)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entryId)));
        if (!_seen.Add(key)) return false;

        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > SeenCapacity)
            _seen.Remove(_seenOrder.Dequeue());
        return true;
    }
}
