using System.Security.Cryptography;
using System.Text;

namespace OtpClipboard.Core;

/// <summary>
/// Bounded sliding-window deduplicator shared across automatic notification sources
/// (Phone Link UIA events, WPN database watcher, and UserNotificationListener)
/// so a single OTP is never copied twice. Keys are stored as per-process HMAC-SHA256
/// digests so plaintext OTP digits never persist in memory.
/// </summary>
public sealed class RecentCodeDeduplicator
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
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
        string digest = ComputeKey(code.Trim());

        lock (_gate)
        {
            if (resolvedWindow > _maxWindow)
                _maxWindow = resolvedWindow;

            PruneLocked(now);
            if (_recent.TryGetValue(digest, out var existing) &&
                (now < existing.ExpiresAt || now - existing.ClaimedAt < resolvedWindow))
            {
                return false;
            }

            claimId = ++_nextClaimId;
            _recent[digest] = (now, now + resolvedWindow, claimId);
            return true;
        }
    }

    public void Release(string? code, long claimId)
    {
        if (claimId == 0 || string.IsNullOrWhiteSpace(code)) return;
        string digest = ComputeKey(code.Trim());

        lock (_gate)
        {
            if (_recent.TryGetValue(digest, out var entry) && entry.ClaimId == claimId)
                _recent.Remove(digest);
        }
    }

    private string ComputeKey(string normalized)
    {
        byte[] input = Encoding.UTF8.GetBytes(normalized);
        try
        {
            byte[] hash = HMACSHA256.HashData(_hmacKey, input);
            return Convert.ToHexString(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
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
