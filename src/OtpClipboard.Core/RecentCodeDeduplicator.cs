namespace OtpClipboard.Core;

/// <summary>
/// Bounded sliding-window deduplicator shared across automatic notification sources
/// (Phone Link UIA events, WPN database watcher, and UserNotificationListener)
/// so a single OTP is never copied twice.
/// </summary>
public sealed class RecentCodeDeduplicator
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly TimeSpan _window;
    private TimeSpan _maxWindow;
    private readonly Dictionary<string, (TimeSpan ClaimedAt, TimeSpan ExpiresAt, long ClaimId)> _recent = new(StringComparer.Ordinal);
    private long _nextClaimId;

    public RecentCodeDeduplicator(TimeSpan? window = null)
    {
        var resolved = window ?? DefaultWindow;
        if (resolved <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window), "Deduplication window must be positive.");
        _window = resolved;
        _maxWindow = resolved;
    }

    public bool TryClaim(string? code, TimeSpan now, out long claimId, TimeSpan? window = null)
    {
        claimId = 0;
        var resolvedWindow = window ?? _window;
        if (resolvedWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window), "Deduplication window must be positive.");
        if (string.IsNullOrWhiteSpace(code)) return false;
        string normalized = code.Trim();

        lock (_gate)
        {
            if (resolvedWindow > _maxWindow)
                _maxWindow = resolvedWindow;

            PruneLocked(now);
            if (_recent.TryGetValue(normalized, out var existing) &&
                (now < existing.ExpiresAt || now - existing.ClaimedAt < resolvedWindow))
            {
                return false;
            }

            claimId = ++_nextClaimId;
            _recent[normalized] = (now, now + resolvedWindow, claimId);
            return true;
        }
    }

    public void Release(string? code, long claimId)
    {
        if (claimId == 0 || string.IsNullOrWhiteSpace(code)) return;
        string normalized = code.Trim();

        lock (_gate)
        {
            if (_recent.TryGetValue(normalized, out var entry) && entry.ClaimId == claimId)
                _recent.Remove(normalized);
        }
    }

    private void PruneLocked(TimeSpan now)
    {
        if (_recent.Count == 0) return;
        List<string>? expired = null;
        foreach (var pair in _recent)
        {
            if (now >= pair.Value.ExpiresAt && now - pair.Value.ClaimedAt >= _maxWindow)
                (expired ??= []).Add(pair.Key);
        }

        if (expired is null) return;
        foreach (string key in expired)
            _recent.Remove(key);
    }
}
