using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public sealed class OutlookEmailHistoryTests
{
    [Fact]
    public void FirstObserveSeedsExistingInboxWithoutCopying()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);

        var initial = new[]
        {
            new OutlookEmailMessage("entry-1", startedAt.AddSeconds(-5), "Sign-in code", "Your verification code is 482910."),
        };

        Assert.Null(history.Observe(initial));
        Assert.Null(history.Observe(initial));
    }

    [Fact]
    public void NewlyArrivedOtpEmailReturnsBypassUnlockCandidateOnce()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);

        Assert.Null(history.Observe([]));

        var arrived = new[]
        {
            new OutlookEmailMessage("entry-2", startedAt.AddSeconds(12), "Action required", "Use security code 739204 to sign in."),
        };

        NotificationCode? code = history.Observe(arrived);
        Assert.NotNull(code);
        Assert.Equal("739204", code.Code);
        Assert.Equal(NotificationSource.OutlookDisplayName, code.Source);
        Assert.True(code.BypassUnlockGate);

        // Same EntryId must not trigger a second time.
        Assert.Null(history.Observe(arrived));
    }

    [Fact]
    public void OldUnseenEmailOutsideClockSkewToleranceIsIgnored()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);
        Assert.Null(history.Observe([]));

        var oldMail = new[]
        {
            new OutlookEmailMessage("entry-old", startedAt.AddMinutes(-10), "Code", "Your verification code is 123456."),
        };

        Assert.Null(history.Observe(oldMail));
    }

    [Fact]
    public void NewestVisibleForManualScanRespectsMaxAgeAndSetsBypassUnlock()
    {
        var now = new DateTimeOffset(2026, 12, 6, 10, 10, 0, TimeSpan.Zero);
        var messages = new[]
        {
            new OutlookEmailMessage("stale", now.AddMinutes(-30), "Old", "Your verification code is 111111."),
            new OutlookEmailMessage("older", now.AddMinutes(-5), "First", "Your verification code is 222222."),
            new OutlookEmailMessage("newer", now.AddMinutes(-1), "Second", "Your verification code is 333333."),
        };

        NotificationCode? newest = OutlookEmailHistory.NewestVisible(messages, now);
        Assert.NotNull(newest);
        Assert.Equal("333333", newest.Code);
        Assert.Equal(NotificationSource.OutlookDisplayName, newest.Source);
        Assert.True(newest.BypassUnlockGate);
    }
}
