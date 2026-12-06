using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public sealed class NotificationSourceTests
{
    [Fact]
    public void IsPhoneLink_MatchesPackageFamilyOrAumid()
    {
        Assert.True(NotificationSource.IsPhoneLink("Microsoft.YourPhone_8wekyb3d8bbwe", null));
        Assert.True(NotificationSource.IsPhoneLink("microsoft.yourphone_8wekyb3d8bbwe", null));
        Assert.True(NotificationSource.IsPhoneLink(null, "Microsoft.YourPhone_8wekyb3d8bbwe!App"));
        Assert.True(NotificationSource.IsPhoneLink(null, "Microsoft.YourPhone_8wekyb3d8bbwe!YourPhoneNotifications_a93464d5-285d-43c5-8256-931228818dcd"));
        Assert.True(NotificationSource.IsPhoneLink(null, "Microsoft.YourPhone_8wekyb3d8bbwe!YourPhoneNotifications_com.apple.MobileSMS"));
        Assert.True(NotificationSource.IsPhoneLink(null, "Microsoft.YourPhone_8wekyb3d8bbwe!YourPhoneNotifications_com.t3tools.t3code"));
        Assert.True(NotificationSource.IsPhoneLink("MicrosoftWindows.CrossDevice_cw5n1h2txyewy", null));
        Assert.True(NotificationSource.IsPhoneLink(null, "MicrosoftWindows.CrossDevice_cw5n1h2txyewy!App"));
        Assert.False(NotificationSource.IsPhoneLink(NotificationSource.SefirahPackageFamilyName, null));
        Assert.False(NotificationSource.IsPhoneLink(NotificationSource.KdeConnectPackageFamilyName, null));
        Assert.False(NotificationSource.IsPhoneLink("Microsoft.Outlook_8wekyb3d8bbwe", "Microsoft.Outlook_8wekyb3d8bbwe!App"));
    }

    [Theory]
    [InlineData("Microsoft.YourPhone_8wekyb3d8bbwe", null, "Phone Link")]
    [InlineData("microsoft.yourphone_8wekyb3d8bbwe", null, "Phone Link")]
    [InlineData(null, "Microsoft.YourPhone_8wekyb3d8bbwe!App", "Phone Link")]
    [InlineData("MicrosoftWindows.CrossDevice_cw5n1h2txyewy", null, "Phone Link")]
    [InlineData(null, "MicrosoftWindows.CrossDevice_cw5n1h2txyewy!App", "Phone Link")]
    [InlineData("shrimqy.Seki-PhoneLink_9yhjgvpvzzxz2", null, "Sefirah")]
    [InlineData("SHRIMQY.SEKI-PHONELINK_9yhjgvpvzzxz2", null, "Sefirah")]
    [InlineData("shrimqy.Seki-PhoneLink_devhash123456", null, "Sefirah")]
    [InlineData(null, "shrimqy.Seki-PhoneLink_9yhjgvpvzzxz2!App", "Sefirah")]
    [InlineData(null, "shrimqy.Seki-PhoneLink_devhash123456!App", "Sefirah")]
    [InlineData("KDEeV.KDEConnect_7vt06qxq7ptv8", null, "KDE Connect")]
    [InlineData("kdeev.kdeconnect_7vt06qxq7ptv8", null, "KDE Connect")]
    [InlineData("KDEeV.KDEConnect_customhash123", null, "KDE Connect")]
    [InlineData(null, "KDEeV.KDEConnect_7vt06qxq7ptv8!App", "KDE Connect")]
    [InlineData(null, "org.kde.kdeconnect", "KDE Connect")]
    [InlineData(null, "org.kde.kdeconnect.daemon", "KDE Connect")]
    [InlineData("", "org.kde.kdeconnect.sms", "KDE Connect")]
    [InlineData(null, "ORG.KDE.KDECONNECT!App", "KDE Connect")]
    public void MatchPhoneBridge_RecognizesSupportedBridges(string? packageFamily, string? appUserModelId, string expected)
    {
        Assert.Equal(expected, NotificationSource.MatchPhoneBridge(packageFamily, appUserModelId));
        Assert.True(NotificationSource.IsPhoneBridge(packageFamily, appUserModelId));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("Microsoft.Outlook_8wekyb3d8bbwe", "Microsoft.Outlook_8wekyb3d8bbwe!App")]
    [InlineData("com.slack.app", "com.slack.app")]
    [InlineData("shrimqy.Seki-PhoneLink_", null)]
    [InlineData(null, "shrimqy.Seki-PhoneLink_!App")]
    [InlineData("KDEeV.KDEConnect_", null)]
    [InlineData(null, "KDEeV.KDEConnect_!App")]
    [InlineData(null, "org.kde.kdeconnector")]
    public void MatchPhoneBridge_RejectsNonBridgeApps(string? packageFamily, string? appUserModelId)
    {
        Assert.Null(NotificationSource.MatchPhoneBridge(packageFamily, appUserModelId));
        Assert.False(NotificationSource.IsPhoneBridge(packageFamily, appUserModelId));
    }

    [Theory]
    [InlineData(null, "Microsoft.Office.OUTLOOK.EXE.15")]
    [InlineData("", "Microsoft.Office.OUTLOOK.EXE.16")]
    [InlineData(null, "microsoft.office.outlook.exe.15")]
    [InlineData("Microsoft.OutlookForWindows_8wekyb3d8bbwe", null)]
    [InlineData("Microsoft.OutlookForWindows_8wekyb3d8bbwe", "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows")]
    [InlineData(null, "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows")]
    public void IsLocalOutlook_RecognizesClassicAndNewOutlook(string? packageFamily, string? appUserModelId)
    {
        Assert.True(NotificationSource.IsLocalOutlook(packageFamily, appUserModelId));
        Assert.False(NotificationSource.IsPhoneBridge(packageFamily, appUserModelId));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("Microsoft.YourPhone_8wekyb3d8bbwe", "Microsoft.YourPhone_8wekyb3d8bbwe!YourPhoneNotifications_com.microsoft.Office.Outlook")]
    [InlineData("Microsoft.OutlookForWindows_", null)]
    [InlineData(null, "Microsoft.OutlookForWindows_!App")]
    [InlineData("com.slack.app", "com.slack.app")]
    public void IsLocalOutlook_RejectsPhoneMirroredAndOtherApps(string? packageFamily, string? appUserModelId)
    {
        Assert.False(NotificationSource.IsLocalOutlook(packageFamily, appUserModelId));
    }

    [Fact]
    public void Describe_FormatsOriginCleanly()
    {
        Assert.Equal("Phone Link", NotificationSource.Describe("Phone Link", NotificationSource.PhoneLinkPackageFamilyName));
        Assert.Equal("Sefirah", NotificationSource.Describe("Sefirah", NotificationSource.SefirahPackageFamilyName));
        Assert.Equal("KDE Connect", NotificationSource.Describe("KDE Connect", NotificationSource.KdeConnectPackageFamilyName));
        Assert.Equal("Slack (com.slack.app)", NotificationSource.Describe("Slack", "com.slack.app"));
        Assert.Equal("Unknown app", NotificationSource.Describe("", null));
    }
}
