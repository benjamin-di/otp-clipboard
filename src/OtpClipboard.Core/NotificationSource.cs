namespace OtpClipboard.Core;

/// <summary>
/// Identifies whether a Windows toast notification originated from a supported
/// phone bridge (Phone Link, Sefirah, KDE Connect) and produces a human-readable source label.
/// </summary>
public static class NotificationSource
{
    public const string PhoneLinkDisplayName = "Phone Link";
    public const string SefirahDisplayName = "Sefirah";
    public const string KdeConnectDisplayName = "KDE Connect";
    public const string OutlookDisplayName = "Outlook";

    /// <summary>
    /// AppUserModelId prefix of Classic Outlook (Win32 Office, e.g. Microsoft.Office.OUTLOOK.EXE.15).
    /// </summary>
    public const string ClassicOutlookAppUserModelIdPrefix = "Microsoft.Office.OUTLOOK.EXE";

    /// <summary>
    /// Package family prefix of New Outlook for Windows (e.g. Microsoft.OutlookForWindows_8wekyb3d8bbwe).
    /// </summary>
    public const string NewOutlookPackageFamilyPrefix = "Microsoft.OutlookForWindows_";

    /// <summary>
    /// Package family name of Microsoft Phone Link. Matched by package identity
    /// rather than localized display name.
    /// </summary>
    public const string PhoneLinkPackageFamilyName = "Microsoft.YourPhone_8wekyb3d8bbwe";

    /// <summary>
    /// Package family name of Windows Cross Device Experience Host, which works
    /// alongside Phone Link on Windows 11.
    /// </summary>
    public const string CrossDevicePackageFamilyName = "MicrosoftWindows.CrossDevice_cw5n1h2txyewy";

    /// <summary>
    /// Store package family name of Sefirah.
    /// </summary>
    public const string SefirahPackageFamilyName = "shrimqy.Seki-PhoneLink_9yhjgvpvzzxz2";

    /// <summary>
    /// Package family prefix of Sefirah, covering sideloaded development builds
    /// whose publisher hash may differ from the Store release.
    /// </summary>
    public const string SefirahPackageFamilyPrefix = "shrimqy.Seki-PhoneLink_";

    /// <summary>
    /// Store package family name of KDE Connect.
    /// </summary>
    public const string KdeConnectPackageFamilyName = "KDEeV.KDEConnect_7vt06qxq7ptv8";

    /// <summary>
    /// Package family prefix of KDE Connect, covering Store and sideloaded builds.
    /// </summary>
    public const string KdeConnectPackageFamilyPrefix = "KDEeV.KDEConnect_";

    /// <summary>
    /// AppUserModelId prefix used by unpackaged/SnoreToast KDE Connect builds.
    /// </summary>
    public const string KdeConnectAppUserModelIdPrefix = "org.kde.kdeconnect";

    private static readonly string[] PhoneLinkFamilyNames =
    [
        PhoneLinkPackageFamilyName,
        CrossDevicePackageFamilyName,
    ];

    public static bool IsPhoneLink(string? packageFamily, string? appUserModelId)
    {
        foreach (string family in PhoneLinkFamilyNames)
        {
            if (string.Equals(packageFamily, family, StringComparison.OrdinalIgnoreCase) ||
                (appUserModelId?.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches a Windows toast notification's package family or AUMID against supported
    /// phone bridges and returns the canonical bridge display name, or <see langword="null"/>.
    /// </summary>
    public static string? MatchPhoneBridge(string? packageFamily, string? appUserModelId)
    {
        if (IsPhoneLink(packageFamily, appUserModelId))
            return PhoneLinkDisplayName;

        if (MatchesPackageFamilyPrefix(packageFamily, appUserModelId, SefirahPackageFamilyPrefix))
            return SefirahDisplayName;

        if (MatchesPackageFamilyPrefix(packageFamily, appUserModelId, KdeConnectPackageFamilyPrefix) ||
            MatchesAumidPrefix(appUserModelId, KdeConnectAppUserModelIdPrefix))
            return KdeConnectDisplayName;

        return null;
    }

    public static bool IsPhoneBridge(string? packageFamily, string? appUserModelId) =>
        MatchPhoneBridge(packageFamily, appUserModelId) is not null;

    /// <summary>
    /// Identifies toast notifications sent by Outlook running locally on this PC
    /// (Classic Win32 Outlook or New Outlook for Windows). Does not match Phone Link
    /// mirrored mobile Outlook notifications.
    /// </summary>
    public static bool IsLocalOutlook(string? packageFamily, string? appUserModelId)
    {
        if (IsPhoneBridge(packageFamily, appUserModelId))
            return false;

        return MatchesAumidPrefix(appUserModelId, ClassicOutlookAppUserModelIdPrefix) ||
               MatchesPackageFamilyPrefix(packageFamily, appUserModelId, NewOutlookPackageFamilyPrefix);
    }

    public static string Describe(string? appName, string? packageFamily)
    {
        string origin = !string.IsNullOrWhiteSpace(appName)
            ? appName.Trim()
            : !string.IsNullOrWhiteSpace(packageFamily) ? packageFamily.Trim() : "Unknown app";

        if (!string.IsNullOrWhiteSpace(packageFamily) &&
            !packageFamily.Equals(origin, StringComparison.OrdinalIgnoreCase) &&
            !IsPhoneBridge(packageFamily, null) &&
            !IsLocalOutlook(packageFamily, null))
        {
            origin += $" ({packageFamily})";
        }

        return origin;
    }

    private static bool MatchesPackageFamilyPrefix(string? packageFamily, string? appUserModelId, string prefix)
    {
        if (packageFamily is not null &&
            packageFamily.Length > prefix.Length &&
            packageFamily.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (appUserModelId is not null &&
            appUserModelId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            int bangIndex = appUserModelId.IndexOf('!');
            if (bangIndex > prefix.Length)
                return true;
        }

        return false;
    }

    private static bool MatchesAumidPrefix(string? appUserModelId, string prefix)
    {
        if (string.IsNullOrEmpty(appUserModelId) ||
            !appUserModelId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (appUserModelId.Length == prefix.Length)
            return true;

        char next = appUserModelId[prefix.Length];
        return next is '.' or '!' or '_' or '-';
    }
}
