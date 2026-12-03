using System.Globalization;
using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public class PhoneLinkCardHistoryTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");
    private static readonly DateTimeOffset Start = new(new DateTime(2025, 11, 5, 21, 3, 18, DateTimeKind.Local));
    private const string Old = "Messages Sender  Verification code 123456";
    private const string Fresh = "Messages Sender  Verification code 654321";

    [Fact]
    public void FirstReachableFeedSeedsEveryRowAndManualScanCanStillReadIt()
    {
        var history = new PhoneLinkCardHistory(Start);
        Assert.Null(history.Observe(null, English));
        Assert.Null(history.Observe([Old, Fresh], English));
        Assert.Null(history.Observe([], English));
        Assert.Null(history.Observe([Fresh, Old], English));
        Assert.Equal("654321", NotificationCode.NewestVisible([Fresh, Old], English)?.Code);
    }

    [Fact]
    public void ValidEmptyFeedAllowsFirstArrivalAndRepeatsAreIgnored()
    {
        var history = new PhoneLinkCardHistory(Start);
        Assert.Null(history.Observe([], English));
        Assert.Equal("654321", history.Observe([Fresh], English)?.Code);
        Assert.Null(history.Observe(null, English));
        Assert.Null(history.Observe([Fresh], English));
    }

    [Fact]
    public void ResumeSeedsCardsDeliveredWhilePaused()
    {
        var first = new PhoneLinkCardHistory(Start);
        Assert.Null(first.Observe([Old], English));
        Assert.Equal("654321", first.Observe([Old, Fresh], English)?.Code);

        var resumed = new PhoneLinkCardHistory(Start.AddMinutes(1));
        const string paused = "Messages Sender  Code 333333";
        Assert.Null(resumed.Observe([Old, Fresh, paused], English));
        Assert.Null(resumed.Observe([paused], English));
        Assert.Equal("222222", resumed.Observe([paused, "Phone Link Sender  Code 222222"], English)?.Code);
    }

    [Fact]
    public void OnlyNewEligibleOtpCardsCompeteAndAllRowsAreRemembered()
    {
        var history = new PhoneLinkCardHistory(Start);
        history.Observe([Old], English);
        string[] rows = [
            "Messages Sender  Verification code 654321  05/11/2025 at 21:03",
            "Phone Link  Verification code 333333  05/11/2025 at 21:04",
            "Calendar  Messages verification code 777777  05/11/2025 at 21:05",
            "MessagesPlus Sender  Code 888888  05/11/2025 at 21:06",
            "Messages Sender  Dinner tomorrow?  05/11/2025 at 21:07",
            Old
        ];
        Assert.Equal("333333", history.Observe(rows, English)?.Code);
        Assert.Null(history.Observe(rows.Reverse().ToArray(), English));
    }

    [Fact]
    public void TimestampDistinguishesReissuedCodeAndRejectsNewlyRealizedOldCard()
    {
        var history = new PhoneLinkCardHistory(Start);
        history.Observe([Fresh + "  05/11/2025 at 21:03"], English);
        Assert.Null(history.Observe([Old + "  05/11/2025 at 21:02"], English));
        Assert.Equal("654321", history.Observe([Fresh + "  05/11/2025 at 21:05"], English)?.Code);
    }
}
