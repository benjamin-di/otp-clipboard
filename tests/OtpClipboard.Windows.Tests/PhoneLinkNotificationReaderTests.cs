using System.Windows.Automation;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class PhoneLinkNotificationReaderTests
{
    [Fact]
    public void TakeTopCardLabelsBoundsToTopFiveAndSkipsBlanks()
    {
        string?[] labels =
        [
            "Messages A  Code 111111",
            "   ",
            null,
            "Messages B  Code 222222",
            "Messages C  Code 333333",
            "Messages D  Code 444444",
            "Messages E  Code 555555",
            "Messages F  Code 666666",
            "Messages G  Code 777777",
        ];

        var top = PhoneLinkNotificationReader.TakeTopCardLabels(labels);
        Assert.Equal(5, top.Count);
        Assert.Equal("Messages A  Code 111111", top[0]);
        Assert.Equal("Messages E  Code 555555", top[4]);
    }

    [Fact]
    public void BuildCardLabelPrefersCardNameAndFallsBackToChildTexts()
    {
        Assert.Equal(
            "Messages Bank  Code 123456",
            PhoneLinkNotificationReader.BuildCardLabel("  Messages Bank  Code 123456  ", ["Ignored"]));

        Assert.Equal(
            "Messages  Bank  Your code is 654321",
            PhoneLinkNotificationReader.BuildCardLabel("  ", ["Messages", null, " ", "Bank", "Your code is 654321"]));

        Assert.Null(PhoneLinkNotificationReader.BuildCardLabel(null, [" ", null]));
    }

    [Fact]
    public void CacheInvalidatesWhenPidOrWindowHandleChanges()
    {
        var hwnd1 = new IntPtr(0x1001);
        var hwnd2 = new IntPtr(0x2002);

        Assert.False(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 42, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 99, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, hwnd1, 42, hwnd2));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(0, hwnd1, 42, hwnd1));
        Assert.True(PhoneLinkNotificationReader.ShouldInvalidateCache(42, IntPtr.Zero, 42, hwnd1));
    }

    [Fact]
    public void IdentifiesNotificationCardsAndRelevantStructureChanges()
    {
        Assert.True(PhoneLinkNotificationReader.IsNotificationCard(
            ControlType.ListItem, PhoneLinkNotificationReader.CardClassName, string.Empty));
        Assert.True(PhoneLinkNotificationReader.IsNotificationCard(
            ControlType.ListItem, "ListViewItem", "NotificationCard_1"));
        Assert.False(PhoneLinkNotificationReader.IsNotificationCard(
            ControlType.Button, "Button", "DismissButton"));

        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildAdded));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildrenBulkAdded));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildrenInvalidated));
        Assert.True(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildrenReordered));
        Assert.False(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildRemoved));
        Assert.False(PhoneLinkNotificationReader.IsRelevantStructureChange(StructureChangeType.ChildrenBulkRemoved));
    }
}
