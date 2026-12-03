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
        Assert.False(NotificationSource.IsPhoneLink("Microsoft.Outlook_8wekyb3d8bbwe", "Microsoft.Outlook_8wekyb3d8bbwe!App"));
    }

    [Fact]
    public void Describe_FormatsOriginCleanly()
    {
        Assert.Equal("Phone Link", NotificationSource.Describe("Phone Link", NotificationSource.PhoneLinkPackageFamilyName));
        Assert.Equal("Slack (com.slack.app)", NotificationSource.Describe("Slack", "com.slack.app"));
        Assert.Equal("Unknown app", NotificationSource.Describe("", null));
    }
}
