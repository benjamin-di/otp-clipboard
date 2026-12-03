using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public class RecentCodeDeduplicatorTests
{
    [Fact]
    public void SuppressesDuplicateCodeAcrossSourcesWithinWindow()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var t0 = TimeSpan.FromSeconds(100);

        Assert.True(dedupe.TryClaim("482910", t0, out long firstClaim));
        Assert.True(firstClaim > 0);
        // Second arrival (e.g. WPN or UserNotificationListener after UIA event) is suppressed.
        Assert.False(dedupe.TryClaim("482910", t0 + TimeSpan.FromMilliseconds(85), out long secondClaim));
        Assert.Equal(0, secondClaim);
        Assert.False(dedupe.TryClaim(" 482910 ", t0 + TimeSpan.FromSeconds(19), out _));
    }

    [Fact]
    public void AllowsSameCodeAgainAfterWindowExpires()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var t0 = TimeSpan.FromSeconds(50);

        Assert.True(dedupe.TryClaim("482910", t0, out _));
        Assert.True(dedupe.TryClaim("482910", t0 + TimeSpan.FromSeconds(20), out _));
    }

    [Fact]
    public void AllowsDistinctCodesSimultaneously()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var t0 = TimeSpan.FromSeconds(10);

        Assert.True(dedupe.TryClaim("111111", t0, out _));
        Assert.True(dedupe.TryClaim("222222", t0 + TimeSpan.FromMilliseconds(50), out _));
        Assert.False(dedupe.TryClaim("111111", t0 + TimeSpan.FromMilliseconds(100), out _));
    }

    [Fact]
    public void ReleaseAllowsRetryOnlyForMatchingClaimId()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var t0 = TimeSpan.FromSeconds(10);

        Assert.True(dedupe.TryClaim("654321", t0, out long claim1));
        dedupe.Release("654321", claim1 + 99);
        Assert.False(dedupe.TryClaim("654321", t0 + TimeSpan.FromSeconds(1), out _));

        dedupe.Release("654321", claim1);
        Assert.True(dedupe.TryClaim("654321", t0 + TimeSpan.FromSeconds(2), out long claim2));
        Assert.NotEqual(claim1, claim2);
    }

    [Fact]
    public void RejectsBlankCodes()
    {
        var dedupe = new RecentCodeDeduplicator();
        Assert.False(dedupe.TryClaim(null, TimeSpan.Zero, out _));
        Assert.False(dedupe.TryClaim("   ", TimeSpan.Zero, out _));
    }

    [Fact]
    public void Custom60SecondWindowSuppressesLaggingNotificationAndBridgeDuplicates()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var bridgeWindow = TimeSpan.FromSeconds(60);
        var t0 = TimeSpan.FromSeconds(100);

        // Bridge claims code with 60s window.
        Assert.True(dedupe.TryClaim("482910", t0, out _, bridgeWindow));

        // Lagging Phone Link notification at +35s (beyond 20s default, inside 60s bridge window) is suppressed.
        Assert.False(dedupe.TryClaim("482910", t0 + TimeSpan.FromSeconds(35), out _));

        // Bridge retry at +59s is also suppressed.
        Assert.False(dedupe.TryClaim("482910", t0 + TimeSpan.FromSeconds(59), out _, bridgeWindow));

        // After 60s expires, code can be claimed again.
        Assert.True(dedupe.TryClaim("482910", t0 + TimeSpan.FromSeconds(60), out _, bridgeWindow));
    }

    [Fact]
    public void Bridge60SecondWindowSuppressesCodeClaimedByNotificationWithin60Seconds()
    {
        var dedupe = new RecentCodeDeduplicator(TimeSpan.FromSeconds(20));
        var bridgeWindow = TimeSpan.FromSeconds(60);
        var t0 = TimeSpan.FromSeconds(200);

        // Notification claims with default 20s window.
        Assert.True(dedupe.TryClaim("918273", t0, out _));

        // Bridge arrives at +40s: within its 60s window of t0, so suppressed.
        Assert.False(dedupe.TryClaim("918273", t0 + TimeSpan.FromSeconds(40), out _, bridgeWindow));

        // Notification at +25s (after 20s default window) is still allowed when only 20s was claimed.
        Assert.True(dedupe.TryClaim("918273", t0 + TimeSpan.FromSeconds(25), out _));
    }
}
