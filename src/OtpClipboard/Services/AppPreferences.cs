using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Windows.Storage;

namespace OtpClipboard.Services;

/// <summary>
/// Persists strict versioned preferences to the current package's LocalFolder using a minimal key=value format.
/// Never stores notification text or OTPs, and never falls back to an unscoped LocalAppData directory.
/// </summary>
public sealed class AppPreferences
{
    public const int CurrentVersion = 2;

    /// <summary>
    /// True only after the user explicitly confirms their source selections.
    /// Defaults to false so no monitoring starts before confirmation.
    /// </summary>
    public bool ConsentConfirmed { get; set; } = false;

    /// <summary>
    /// Enables phone bridge notifications (Phone Link, Sefirah, KDE Connect).
    /// Defaults to true as an initial setup suggestion only; no work starts while <see cref="ConsentConfirmed"/> is false.
    /// </summary>
    public bool WatchPhone { get; set; } = true;

    /// <summary>
    /// Enables local Outlook notifications and Classic Outlook message checks. Defaults to false (explicit opt-in).
    /// </summary>
    public bool WatchLocalOutlook { get; set; } = false;

    /// <summary>
    /// Enables notifications from other Windows apps outside phone bridges and local Outlook. Defaults to false (explicit opt-in).
    /// </summary>
    public bool WatchOtherApps { get; set; } = false;

    /// <summary>
    /// Enables the local bridge named pipe. Defaults to false (explicit opt-in).
    /// </summary>
    public bool AllowLocalBridgePipe { get; set; } = false;

    public bool ShowPopup { get; set; } = true;
    public bool AutoClearClipboard { get; set; } = true;
    public bool RequireUnlock { get; set; } = false;

    /// <summary>
    /// Optional 64-char lowercase hex SHA-256 hash of a pre-shared unlock token (held in 1Password)
    /// that authorizes a single-use, short-lived unlock lease over the local bridge pipe.
    /// </summary>
    public string? UnlockTokenHash { get; set; }

    /// <summary>
    /// True when any selected source requires Windows Notification Listener access.
    /// </summary>
    internal bool NeedsNotificationAccess => WatchPhone || WatchLocalOutlook || WatchOtherApps;

    public const string FileName = "preferences.cfg";
    internal const string LegacyFileName = "preferences.json";

    private const string VersionKey = "Version";
    private const string LegacyPhoneLinkOnlyKey = "PhoneLinkOnly";

    private static readonly SemaphoreSlim FileGate = new(1, 1);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static AppPreferences CreateFailClosed() => new()
    {
        ConsentConfirmed = false,
        WatchPhone = false,
        WatchLocalOutlook = false,
        WatchOtherApps = false,
        AllowLocalBridgePipe = false,
        ShowPopup = true,
        AutoClearClipboard = true,
        RequireUnlock = false,
        UnlockTokenHash = null,
    };

    internal static string ResolvePreferencesPath()
    {
        try
        {
            string localFolder = ApplicationData.Current.LocalFolder.Path;
            if (string.IsNullOrWhiteSpace(localFolder))
                throw new InvalidOperationException("Package-scoped LocalFolder is unavailable.");
            return Path.Combine(localFolder, FileName);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Package-scoped LocalFolder is unavailable.", ex);
        }
    }

    public static Task<AppPreferences> LoadAsync() => LoadAsync(ResolvePreferencesPath());

    internal static async Task<AppPreferences> LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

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
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Same-package legacy preferences.json migration (read-only; requires reconfirmation).
                    string? dir = Path.GetDirectoryName(path);
                    if (string.IsNullOrEmpty(dir))
                        return new AppPreferences();

                    string legacyPath = Path.Combine(dir, LegacyFileName);
                    try
                    {
                        string legacyJson = await File.ReadAllTextAsync(legacyPath, Utf8);
                        return ParseLegacyJson(legacyJson);
                    }
                    catch (Exception legacyEx) when (legacyEx is FileNotFoundException or DirectoryNotFoundException)
                    {
                        return new AppPreferences();
                    }
                    catch (Exception legacyEx) when (legacyEx is IOException or UnauthorizedAccessException or DecoderFallbackException)
                    {
                        Debug.WriteLine($"Failed to read legacy preferences: {legacyEx.GetType().Name}");
                        return CreateFailClosed();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
                {
                    Debug.WriteLine($"Failed to read preferences: {ex.GetType().Name}");
                    return CreateFailClosed();
                }
            });
        }
        finally
        {
            FileGate.Release();
        }
    }

    public Task SaveAsync() => SaveAsync(ResolvePreferencesPath());

    internal async Task SaveAsync(string path, Action? afterInvalidation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string formatted = FormatKeyValue(this);
        await FileGate.WaitAsync();
        try
        {
            // Invalidate before yielding to the message loop. If the process
            // exits before the atomic replacement, restart requires confirmation.
            if (File.Exists(path))
            {
                InvalidatePriorConsent(path);
                afterInvalidation?.Invoke();
            }
            await WriteAtomicallyAsync(path, formatted);
        }
        finally
        {
            FileGate.Release();
        }
    }

    internal static string FormatKeyValue(AppPreferences prefs)
    {
        string? normalizedHash = NormalizeTokenHash(prefs.UnlockTokenHash);
        var sb = new StringBuilder(256);
        sb.Append(VersionKey).Append('=').Append(CurrentVersion).Append('\n');
        sb.Append(nameof(ConsentConfirmed)).Append('=').Append(FormatBool(prefs.ConsentConfirmed)).Append('\n');
        sb.Append(nameof(WatchPhone)).Append('=').Append(FormatBool(prefs.WatchPhone)).Append('\n');
        sb.Append(nameof(WatchLocalOutlook)).Append('=').Append(FormatBool(prefs.WatchLocalOutlook)).Append('\n');
        sb.Append(nameof(WatchOtherApps)).Append('=').Append(FormatBool(prefs.WatchOtherApps)).Append('\n');
        sb.Append(nameof(AllowLocalBridgePipe)).Append('=').Append(FormatBool(prefs.AllowLocalBridgePipe)).Append('\n');
        sb.Append(nameof(ShowPopup)).Append('=').Append(FormatBool(prefs.ShowPopup)).Append('\n');
        sb.Append(nameof(AutoClearClipboard)).Append('=').Append(FormatBool(prefs.AutoClearClipboard)).Append('\n');
        sb.Append(nameof(RequireUnlock)).Append('=').Append(FormatBool(prefs.RequireUnlock)).Append('\n');
        if (normalizedHash is not null)
            sb.Append(nameof(UnlockTokenHash)).Append('=').Append(normalizedHash).Append('\n');
        return sb.ToString();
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
        if (string.IsNullOrWhiteSpace(content))
            return CreateFailClosed();

        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;

            int sep = trimmed.IndexOf('=');
            if (sep <= 0)
                return CreateFailClosed();

            string key = trimmed[..sep].Trim();
            string rawValue = trimmed[(sep + 1)..].Trim();
            if (key.Length == 0 || !entries.TryAdd(key, rawValue))
                return CreateFailClosed();
        }

        if (entries.Count == 0)
            return CreateFailClosed();

        if (entries.TryGetValue(VersionKey, out string? versionRaw))
        {
            if (!int.TryParse(versionRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int version)
                || version != CurrentVersion)
                return CreateFailClosed();

            return ParseVersionedEntries(entries);
        }

        return ParseLegacyEntries(entries);
    }

    internal static AppPreferences ParseLegacyJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return CreateFailClosed();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return CreateFailClosed();

            var migrated = new AppPreferences
            {
                ConsentConfirmed = false,
                WatchPhone = true,
                WatchLocalOutlook = false,
                WatchOtherApps = false,
                AllowLocalBridgePipe = false,
            };

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (!keys.Add(prop.Name)) return CreateFailClosed();
                if (prop.Name.Equals(nameof(ShowPopup), StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryGetStrictBool(prop.Value, out bool val))
                        return CreateFailClosed();
                    migrated.ShowPopup = val;
                }
                else if (prop.Name.Equals(nameof(AutoClearClipboard), StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryGetStrictBool(prop.Value, out bool val))
                        return CreateFailClosed();
                    migrated.AutoClearClipboard = val;
                }
                else if (prop.Name.Equals(nameof(RequireUnlock), StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryGetStrictBool(prop.Value, out bool val))
                        return CreateFailClosed();
                    migrated.RequireUnlock = val;
                }
                else if (prop.Name.Equals(LegacyPhoneLinkOnlyKey, StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Equals(nameof(WatchLocalOutlook), StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Equals(nameof(AllowLocalBridgePipe), StringComparison.OrdinalIgnoreCase))
                {
                    // Validate type, but keep broad/opt-in sources disabled until reconfirmed.
                    if (!TryGetStrictBool(prop.Value, out _))
                        return CreateFailClosed();
                }
                else if (prop.Name.Equals(nameof(UnlockTokenHash), StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        migrated.UnlockTokenHash = null;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string? normalized = NormalizeTokenHash(prop.Value.GetString());
                        if (normalized is null)
                            return CreateFailClosed();
                        migrated.UnlockTokenHash = normalized;
                    }
                    else
                    {
                        return CreateFailClosed();
                    }
                }
                else
                {
                    return CreateFailClosed();
                }
            }

            return keys.Count > 0 ? migrated : CreateFailClosed();
        }
        catch (JsonException)
        {
            return CreateFailClosed();
        }
    }

    private static AppPreferences ParseVersionedEntries(Dictionary<string, string> entries)
    {
        bool? consentConfirmed = null;
        bool? watchPhone = null;
        bool? watchLocalOutlook = null;
        bool? watchOtherApps = null;
        bool? allowLocalBridgePipe = null;
        bool? showPopup = null;
        bool? autoClearClipboard = null;
        bool? requireUnlock = null;
        string? unlockTokenHash = null;

        foreach (var (key, rawValue) in entries)
        {
            if (key.Equals(VersionKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (key.Equals(nameof(UnlockTokenHash), StringComparison.OrdinalIgnoreCase))
            {
                string? normalized = NormalizeTokenHash(rawValue);
                if (normalized is null)
                    return CreateFailClosed();
                unlockTokenHash = normalized;
                continue;
            }

            if (!bool.TryParse(rawValue, out bool value))
                return CreateFailClosed();

            if (key.Equals(nameof(ConsentConfirmed), StringComparison.OrdinalIgnoreCase))
                consentConfirmed = value;
            else if (key.Equals(nameof(WatchPhone), StringComparison.OrdinalIgnoreCase))
                watchPhone = value;
            else if (key.Equals(nameof(WatchLocalOutlook), StringComparison.OrdinalIgnoreCase))
                watchLocalOutlook = value;
            else if (key.Equals(nameof(WatchOtherApps), StringComparison.OrdinalIgnoreCase))
                watchOtherApps = value;
            else if (key.Equals(nameof(AllowLocalBridgePipe), StringComparison.OrdinalIgnoreCase))
                allowLocalBridgePipe = value;
            else if (key.Equals(nameof(ShowPopup), StringComparison.OrdinalIgnoreCase))
                showPopup = value;
            else if (key.Equals(nameof(AutoClearClipboard), StringComparison.OrdinalIgnoreCase))
                autoClearClipboard = value;
            else if (key.Equals(nameof(RequireUnlock), StringComparison.OrdinalIgnoreCase))
                requireUnlock = value;
            else
                return CreateFailClosed();
        }

        if (consentConfirmed is null
            || watchPhone is null
            || watchLocalOutlook is null
            || watchOtherApps is null
            || allowLocalBridgePipe is null
            || showPopup is null
            || autoClearClipboard is null
            || requireUnlock is null)
        {
            return CreateFailClosed();
        }

        return new AppPreferences
        {
            ConsentConfirmed = consentConfirmed.Value,
            WatchPhone = watchPhone.Value,
            WatchLocalOutlook = watchLocalOutlook.Value,
            WatchOtherApps = watchOtherApps.Value,
            AllowLocalBridgePipe = allowLocalBridgePipe.Value,
            ShowPopup = showPopup.Value,
            AutoClearClipboard = autoClearClipboard.Value,
            RequireUnlock = requireUnlock.Value,
            UnlockTokenHash = unlockTokenHash,
        };
    }

    private static AppPreferences ParseLegacyEntries(Dictionary<string, string> entries)
    {
        var migrated = new AppPreferences
        {
            ConsentConfirmed = false,
            WatchPhone = true,
            WatchLocalOutlook = false,
            WatchOtherApps = false,
            AllowLocalBridgePipe = false,
        };

        foreach (var (key, rawValue) in entries)
        {
            if (key.Equals(nameof(UnlockTokenHash), StringComparison.OrdinalIgnoreCase))
            {
                string? normalized = NormalizeTokenHash(rawValue);
                if (normalized is null)
                    return CreateFailClosed();
                migrated.UnlockTokenHash = normalized;
                continue;
            }

            if (!bool.TryParse(rawValue, out bool value))
                return CreateFailClosed();

            if (key.Equals(nameof(ShowPopup), StringComparison.OrdinalIgnoreCase))
                migrated.ShowPopup = value;
            else if (key.Equals(nameof(AutoClearClipboard), StringComparison.OrdinalIgnoreCase))
                migrated.AutoClearClipboard = value;
            else if (key.Equals(nameof(RequireUnlock), StringComparison.OrdinalIgnoreCase))
                migrated.RequireUnlock = value;
            else if (key.Equals(LegacyPhoneLinkOnlyKey, StringComparison.OrdinalIgnoreCase)
                || key.Equals(nameof(WatchLocalOutlook), StringComparison.OrdinalIgnoreCase)
                || key.Equals(nameof(AllowLocalBridgePipe), StringComparison.OrdinalIgnoreCase))
            {
                // Validated as boolean; broad/opt-in sources remain disabled until reconfirmed.
            }
            else
            {
                // Unknown keys or v2-only keys without a Version header fail closed.
                return CreateFailClosed();
            }
        }

        return migrated;
    }

    private static bool TryGetStrictBool(JsonElement element, out bool value)
    {
        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }

    private static string FormatBool(bool value) => value ? "true" : "false";

    private static void InvalidatePriorConsent(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(Utf8.GetBytes(FormatKeyValue(CreateFailClosed())));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only file may still be removable. If both operations fail,
            // propagate the error and keep monitoring blocked for this session.
            File.Delete(path);
        }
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
                if (tempPath is not null && File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to clean temporary preferences file: {ex.GetType().Name}");
            }
        }
    }
}
