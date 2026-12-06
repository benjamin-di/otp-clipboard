using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public sealed class OutlookEmailHistoryTests
{
    [Fact]
    public void FirstObserveSeedsPreExistingInboxWithoutCopying()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);

        var initial = new[]
        {
            new OutlookEmailMessage("entry-1", startedAt.AddSeconds(-5), "Sign-in code", "Your verification code is 482910."),
        };

        Assert.False(history.IsSeen("entry-1"));
        Assert.Null(history.Observe(initial, startedAt.AddSeconds(1)));
        Assert.True(history.IsSeen("entry-1"));
        Assert.Null(history.Observe(initial, startedAt.AddSeconds(2)));
    }

    [Fact]
    public void FirstObserveAfterDelayedOutlookLaunchCapturesPostStartEmail()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);

        // Outlook wasn't running at startup (null), then launched at +10m with a fresh OTP email.
        Assert.Null(history.Observe(null, startedAt.AddMinutes(1)));

        var now = startedAt.AddMinutes(10);
        var firstRead = new[]
        {
            new OutlookEmailMessage("old-prestart", startedAt.AddMinutes(-1), "Old", "Your verification code is 111111."),
            new OutlookEmailMessage("fresh-poststart", now.AddSeconds(-5), "Fresh", "Your verification code is 839471."),
        };

        NotificationCode? code = history.Observe(firstRead, now);
        Assert.NotNull(code);
        Assert.Equal("839471", code.Code);
        Assert.True(code.BypassUnlockGate);
        Assert.True(history.IsSeen("old-prestart"));
        Assert.True(history.IsSeen("fresh-poststart"));
    }

    [Fact]
    public void NewlyArrivedOtpEmailReturnsBypassUnlockCandidateOnce()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);

        Assert.Null(history.Observe([], startedAt));

        var arrivedAt = startedAt.AddSeconds(12);
        var arrived = new[]
        {
            new OutlookEmailMessage("entry-2", arrivedAt, "Action required", "Use security code 739204 to sign in."),
        };

        NotificationCode? code = history.Observe(arrived, arrivedAt.AddSeconds(2));
        Assert.NotNull(code);
        Assert.Equal("739204", code.Code);
        Assert.Equal(NotificationSource.OutlookDisplayName, code.Source);
        Assert.True(code.BypassUnlockGate);

        // Same EntryId must not trigger a second time.
        Assert.Null(history.Observe(arrived, arrivedAt.AddSeconds(5)));
    }

    [Fact]
    public void OldUnseenEmailBeyondMaxAgeIsIgnoredAndMinReceivedAtAdvances()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var history = new OutlookEmailHistory(startedAt);
        Assert.Null(history.Observe([], startedAt));

        // 2 hours later, an unseen email from 10:01 (after startedAt, but > 5 min old) must be ignored.
        var twoHoursLater = startedAt.AddHours(2);
        var stale = new[]
        {
            new OutlookEmailMessage("entry-stale", startedAt.AddMinutes(1), "Code", "Your verification code is 123456."),
        };

        Assert.Null(history.Observe(stale, twoHoursLater));
        Assert.Equal(twoHoursLater - OutlookEmailHistory.DefaultMaxAge, history.ComputeMinReceivedAt(twoHoursLater));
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
