using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Storage;

namespace OtpClipboard.Services;

/// <summary>
/// Persists only boolean preferences to LocalFolder using a minimal key=value format.
/// Never stores notification text or OTPs.
/// </summary>
public sealed class AppPreferences
{
    /// <summary>
    /// Restricts toast capture to supported phone bridges (Phone Link, Sefirah, KDE Connect).
    /// Persisted under <c>PhoneLinkOnly</c> for backward compatibility with existing configs.
    /// </summary>
    public bool PhoneLinkOnly { get; set; } = true;
    public bool ShowPopup { get; set; } = true;
    public bool AutoClearClipboard { get; set; } = true;
    public bool AllowLocalBridgePipe { get; set; } = false;
    public bool RequireUnlock { get; set; } = false;
    public bool WatchLocalOutlook { get; set; } = true;
    /// <summary>
    /// Optional 64-char lowercase hex SHA-256 hash of a pre-shared unlock token (held in 1Password)
    /// that authorizes a single-use, short-lived unlock lease over the local bridge pipe.
    /// </summary>
    public string? UnlockTokenHash { get; set; }

    public const string FileName = "preferences.cfg";
    internal const string LegacyFileName = "preferences.json";

    private static readonly SemaphoreSlim FileGate = new(1, 1);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex LegacyJsonBoolRegex = new(
        "\"(?<key>PhoneLinkOnly|ShowPopup|AutoClearClipboard)\"\\s*:\\s*(?<val>true|false)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static string ResolvePreferencesPath()
    {
        try
        {
            return Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
        }
        catch
        {
            string fallbackDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OtpClipboard");
            Directory.CreateDirectory(fallbackDir);
            return Path.Combine(fallbackDir, FileName);
        }
    }

    public static Task<AppPreferences> LoadAsync() => LoadAsync(ResolvePreferencesPath());

    internal static async Task<AppPreferences> LoadAsync(string path)
    {
        await FileGate.WaitAsync();
        try
        {
            return await Task.Run(async () =>
            {
                try
                {
                    string content = await File.ReadAllTextAsync(path, Utf8);
                    return ParseKeyValue(content);
                }
                catch (FileNotFoundException)
                {
                    // One-time migration from legacy preferences.json without System.Text.Json.
                    string? dir = Path.GetDirectoryName(path);
                    if (string.IsNullOrEmpty(dir))
                        return new AppPreferences();

                    string legacyPath = Path.Combine(dir, LegacyFileName);
                    string legacyJson;
                    try
                    {
                        legacyJson = await File.ReadAllTextAsync(legacyPath, Utf8);
                    }
                    catch (FileNotFoundException)
                    {
                        return new AppPreferences();
                    }

                    var migrated = ParseLegacyJson(legacyJson);
                    try
                    {
                        await WriteAtomicallyAsync(path, FormatKeyValue(migrated));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Debug.WriteLine($"Failed to persist migrated preferences: {ex}");
                    }

                    return migrated;
                }
            });
        }
        finally
        {
            FileGate.Release();
        }
    }

    public Task SaveAsync() => SaveAsync(ResolvePreferencesPath());

    internal async Task SaveAsync(string path)
    {
        string formatted = FormatKeyValue(new AppPreferences
        {
            PhoneLinkOnly = PhoneLinkOnly,
            ShowPopup = ShowPopup,
            AutoClearClipboard = AutoClearClipboard,
            AllowLocalBridgePipe = AllowLocalBridgePipe,
            RequireUnlock = RequireUnlock,
            WatchLocalOutlook = WatchLocalOutlook,
            UnlockTokenHash = NormalizeTokenHash(UnlockTokenHash),
        });

        await FileGate.WaitAsync();
        try
        {
            await Task.Run(() => WriteAtomicallyAsync(path, formatted));
        }
        finally
        {
            FileGate.Release();
        }
    }

    internal static string FormatKeyValue(AppPreferences prefs)
    {
        string? normalizedHash = NormalizeTokenHash(prefs.UnlockTokenHash);
        string body =
            $"PhoneLinkOnly={(prefs.PhoneLinkOnly ? "true" : "false")}\n" +
            $"ShowPopup={(prefs.ShowPopup ? "true" : "false")}\n" +
            $"AutoClearClipboard={(prefs.AutoClearClipboard ? "true" : "false")}\n" +
            $"AllowLocalBridgePipe={(prefs.AllowLocalBridgePipe ? "true" : "false")}\n" +
            $"RequireUnlock={(prefs.RequireUnlock ? "true" : "false")}\n" +
            $"WatchLocalOutlook={(prefs.WatchLocalOutlook ? "true" : "false")}\n";
        if (normalizedHash is not null)
            body += $"UnlockTokenHash={normalizedHash}\n";
        return body;
    }

    internal static string? NormalizeTokenHash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length != 64) return null;
        foreach (char c in trimmed)
        {
            bool isHex = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!isHex) return null;
        }
        return trimmed.ToLowerInvariant();
    }

    internal static AppPreferences ParseKeyValue(string content)
    {
        var prefs = new AppPreferences();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;
            int sep = trimmed.IndexOf('=');
            if (sep <= 0) continue;

            string key = trimmed[..sep].Trim();
            string rawValue = trimmed[(sep + 1)..].Trim();
            if (key.Equals(nameof(UnlockTokenHash), StringComparison.OrdinalIgnoreCase))
            {
                prefs.UnlockTokenHash = NormalizeTokenHash(rawValue);
                continue;
            }
            if (!bool.TryParse(rawValue, out bool value)) continue;

            ApplyKey(prefs, key, value);
        }

        return prefs;
    }

    internal static AppPreferences ParseLegacyJson(string json)
    {
        var prefs = new AppPreferences();
        foreach (Match match in LegacyJsonBoolRegex.Matches(json))
        {
            if (bool.TryParse(match.Groups["val"].Value, out bool value))
                ApplyKey(prefs, match.Groups["key"].Value, value);
        }

        return prefs;
    }

    private static void ApplyKey(AppPreferences prefs, string key, bool value)
    {
        if (key.Equals(nameof(PhoneLinkOnly), StringComparison.OrdinalIgnoreCase))
            prefs.PhoneLinkOnly = value;
        else if (key.Equals(nameof(ShowPopup), StringComparison.OrdinalIgnoreCase))
            prefs.ShowPopup = value;
        else if (key.Equals(nameof(AutoClearClipboard), StringComparison.OrdinalIgnoreCase))
            prefs.AutoClearClipboard = value;
        else if (key.Equals(nameof(AllowLocalBridgePipe), StringComparison.OrdinalIgnoreCase))
            prefs.AllowLocalBridgePipe = value;
        else if (key.Equals(nameof(RequireUnlock), StringComparison.OrdinalIgnoreCase))
            prefs.RequireUnlock = value;
        else if (key.Equals(nameof(WatchLocalOutlook), StringComparison.OrdinalIgnoreCase))
            prefs.WatchLocalOutlook = value;
    }

    private static async Task WriteAtomicallyAsync(string path, string content)
    {
        string? tempPath = null;
        try
        {
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(tempPath, content, Utf8);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (tempPath is not null) File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to clean temporary preferences file: {ex}");
            }
        }
    }
}
