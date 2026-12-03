namespace OtpClipboard.Core;

/// <summary>
/// Identifies whether a Windows toast notification originated from Phone Link
/// and produces a human-readable source label.
/// </summary>
public static class NotificationSource
{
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

    public static string Describe(string? appName, string? packageFamily)
    {
        string origin = !string.IsNullOrWhiteSpace(appName)
            ? appName.Trim()
            : !string.IsNullOrWhiteSpace(packageFamily) ? packageFamily.Trim() : "Unknown app";

        if (!string.IsNullOrWhiteSpace(packageFamily) &&
            !packageFamily.Equals(origin, StringComparison.OrdinalIgnoreCase) &&
            !IsPhoneLink(packageFamily, null))
        {
            origin += $" ({packageFamily})";
        }

        return origin;
    }
}
