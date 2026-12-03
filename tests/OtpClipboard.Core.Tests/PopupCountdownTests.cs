using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public class PopupCountdownTests
{
    [Theory]
    [InlineData("482910", "482 910")]
    [InlineData("01234567", "0123 4567")]
    [InlineData("1234", "1234")]
    [InlineData("01234", "01234")]
    [InlineData("0123456", "0123456")]
    public void GroupDigitsForDisplay(string code, string display) =>
        Assert.Equal(display, PopupCountdown.FormatDigits(code));

    private sealed class ManualClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Fact]
    public void OnlyUnhoveredTimeCountsTowardsExpiry()
    {
        var clock = new ManualClock();
        var timer = new PopupCountdown(clock);
        Assert.Equal(TimeSpan.FromSeconds(20), timer.Remaining);
        clock.Milliseconds = 7500;
        timer.SetPaused(true);
        clock.Milliseconds = 60000;
        timer.SetPaused(true);
        Assert.Equal(TimeSpan.FromMilliseconds(12500), timer.Remaining);
        timer.SetPaused(false);
        clock.Milliseconds += 12499;
        timer.SetPaused(false);
        Assert.Equal(TimeSpan.FromMilliseconds(1), timer.Remaining);
        clock.Milliseconds += 100;
        Assert.Equal(TimeSpan.Zero, timer.Remaining);
    }
}
