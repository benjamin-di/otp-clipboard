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
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultManualScanMaxAge = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private bool _seeded;

    public DateTimeOffset StartedAt => startedAt;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="entryId"/> has already been observed
    /// in this session. Thread-safe so the COM reader can skip opening seen items.
    /// </summary>
    public bool IsSeen(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return false;
        string key = ComputeDigest(entryId);
        lock (_gate)
            return _seen.Contains(key);
    }

    /// <summary>
    /// Computes the earliest email timestamp worth inspecting for automatic monitoring,
    /// advancing with wall-clock time so old emails in secondary stores are never re-copied.
    /// </summary>
    public DateTimeOffset ComputeMinReceivedAt(DateTimeOffset now)
    {
        DateTimeOffset sessionFloor = startedAt - ClockSkewTolerance;
        DateTimeOffset ageFloor = now - DefaultMaxAge;
        return sessionFloor > ageFloor ? sessionFloor : ageFloor;
    }

    /// <summary>
    /// Observes the current top-N Inbox messages from local Outlook.
    /// <see langword="null"/> means Outlook was unavailable; an empty list is a valid baseline.
    /// </summary>
    public NotificationCode? Observe(IReadOnlyList<OutlookEmailMessage>? messages, DateTimeOffset? now = null)
    {
        if (messages is null) return null;

        DateTimeOffset resolvedNow = now ?? DateTimeOffset.Now;
        NotificationCode? newest = null;
        lock (_gate)
        {
            bool wasSeeded = _seeded;
            foreach (OutlookEmailMessage message in messages)
            {
                if (string.IsNullOrWhiteSpace(message.EntryId)) continue;
                if (!RememberLocked(message.EntryId)) continue;

                // During the first non-null scan, suppress pre-existing inbox mail (ReceivedAt <= startedAt),
                // but allow genuinely new mail that arrived after startedAt (e.g. if Outlook launched later).
                if (!wasSeeded && message.ReceivedAt <= startedAt) continue;

                if (startedAt - message.ReceivedAt > ClockSkewTolerance) continue;
                if (resolvedNow - message.ReceivedAt > DefaultMaxAge) continue;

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
        }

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

    private bool RememberLocked(string entryId)
    {
        string key = ComputeDigest(entryId);
        if (!_seen.Add(key)) return false;

        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > SeenCapacity)
            _seen.Remove(_seenOrder.Dequeue());
        return true;
    }

    private static string ComputeDigest(string entryId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entryId)));
}
