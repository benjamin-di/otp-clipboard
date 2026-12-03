using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OtpClipboard.Core;

/// <summary>Owned by one monitoring session. Only card fingerprints survive a scan.</summary>
public sealed class PhoneLinkCardHistory(DateTimeOffset startedAt)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private bool _seeded;

    // null means the provider was unavailable. An available, empty feed is a valid baseline.
    public NotificationCode? Observe(IReadOnlyList<string>? rows, CultureInfo culture)
    {
        if (rows is null) return null;
        NotificationCode? newest = null;
        foreach (string row in rows)
        {
            string label = row.Trim();
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label)));
            if (!_seen.Add(key) || !_seeded) continue;
            if (!FromApp(label, "Messages") && !FromApp(label, "Phone Link")) continue;

            var candidate = NotificationCode.FromPhoneLinkRow(label, culture);
            // Phone Link displays minute precision. Scrolling can realize older, unseen rows.
            if (candidate?.ReceivedAt is { } time && startedAt - time >= TimeSpan.FromMinutes(1)) continue;
            newest = NotificationCode.Newest(newest, candidate);
        }
        _seeded = true;
        return newest;
    }

    private static bool FromApp(string label, string app) =>
        label.StartsWith(app, StringComparison.OrdinalIgnoreCase) &&
        label.Length > app.Length && char.IsWhiteSpace(label[app.Length]);
}
