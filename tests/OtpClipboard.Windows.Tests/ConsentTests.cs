using Windows.UI.Notifications;
using Access = Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus;
using OtpClipboard.Core;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public sealed class ConsentTests
{
    [Fact]
    public async Task FreshSetupRejectsEvenAValidBridgeMessage()
    {
        var ui = new SynchronizationContext();
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard);
        monitor.Preferences.RequireUnlock = true;
        int pending = 0;
        monitor.LockedCodeReceived += (_, _) => pending++;
        Assert.Equal(LocalBridgeProtocol.ResponseRejected,
            await monitor.IngestFromLocalBridgeAsync(new("Sample", null, "482910")));
        Assert.Equal(0, pending);
    }

    internal sealed class Feed : INotificationFeed
    {
        public Access Status = Access.Allowed;
        public int Requests, Reads, Probes;
        public Action<uint>? Added;
        public Action? OnRequest;
        public TaskCompletionSource<IReadOnlyList<UserNotification>>? Delay;
        public Access GetAccessStatus() { Probes++; return Status; }
        public Task RequestAccessAsync() { Requests++; OnRequest?.Invoke(); return Task.CompletedTask; }
        public void Subscribe(Action<uint> added) => Added = added;
        public void Unsubscribe() => Added = null;
        public UserNotification? GetNotification(uint id) { Reads++; return null; }
        public Task<IReadOnlyList<UserNotification>> GetToastsAsync()
        {
            Reads++;
            return Delay?.Task ?? Task.FromResult<IReadOnlyList<UserNotification>>([]);
        }
    }

    internal sealed class Mail : ILocalOutlookReader
    {
        public int Reads;
        public Task<OutlookReadResult> ReadRecentInboxAsync(DateTimeOffset since, int count,
            Func<string, bool>? seen, CancellationToken cancellation)
        {
            Reads++;
            return Task.FromResult(new OutlookReadResult([], true));
        }
        public void Dispose() { }
    }

    private static AppPreferences Selected(bool outlook = false, bool other = false) => new()
    {
        ConsentConfirmed = true, WatchPhone = false, WatchLocalOutlook = outlook,
        WatchOtherApps = other, RequireUnlock = true
    };

    private static Task Persist(AppPreferences _) => Task.CompletedTask;

    [Fact]
    public async Task AccessPromptFollowsPersistenceAndNeverRunsFromScanOrResume()
    {
        var feed = new Feed { Status = Access.Unspecified };
        var mail = new Mail();
        var ui = SynchronizationContext.Current!;
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard, null, mail, feed, () => 1);
        monitor.RefreshAccess();
        await monitor.ScanCurrentNotificationsAsync();
        Assert.Equal(0, feed.Probes);
        bool persisted = false;
        feed.OnRequest = () => feed.Status = persisted ? Access.Denied : Access.Allowed;
        await monitor.ApplyAsync(Selected(outlook: true), _ => { persisted = true; return Task.CompletedTask; });
        Assert.Equal(Access.Denied, feed.Status);
        Assert.False(monitor.IsMonitoring);
        await monitor.ScanCurrentNotificationsAsync();
        monitor.SetSessionLocked(true);
        monitor.SetSessionLocked(false);
        Assert.Equal(1, feed.Requests);
        Assert.Equal(0, feed.Reads + mail.Reads);
        feed.Status = Access.Allowed;
        monitor.RefreshAccess();
        Assert.True(monitor.CanScan);
        Assert.Equal(1, mail.Reads);
        await monitor.ScanCurrentNotificationsAsync();
        Assert.Equal(2, mail.Reads);
        Assert.Equal(1, feed.Reads);
        feed.Status = Access.Denied;
        await monitor.ScanCurrentNotificationsAsync();
        Assert.Null(feed.Added);
        Assert.Equal(2, mail.Reads);
        Assert.False(monitor.IsMonitoring);
    }

    [Fact]
    public async Task FailedRestrictionBlocksEveryRestartUntilRetry()
    {
        var feed = new Feed();
        var mail = new Mail();
        var ui = SynchronizationContext.Current!;
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard, null, mail, feed, () => 1);
        await monitor.ApplyAsync(Selected(outlook: true), Persist);
        Assert.NotNull(feed.Added);
        var write = new TaskCompletionSource();
        var save = monitor.ApplyAsync(Selected(), _ => write.Task);
        Assert.False(monitor.IsMonitoring);
        Assert.Null(feed.Added);
        write.SetException(new IOException("synthetic write failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => save);
        monitor.RefreshAccess();
        monitor.TogglePause();
        monitor.TogglePause();
        await monitor.ScanCurrentNotificationsAsync();
        Assert.True(monitor.SaveFailed);
        Assert.False(monitor.CanScan);
        Assert.Equal(1, mail.Reads);
        Assert.Equal(0, feed.Reads);
        await monitor.ApplyAsync(Selected(other: true), Persist);
        Assert.True(monitor.CanScan);
        await monitor.ScanCurrentNotificationsAsync();
        Assert.Equal(1, mail.Reads);
        Assert.Equal(1, feed.Reads);
        await monitor.ApplyAsync(Selected(), Persist);
        Assert.False(monitor.IsMonitoring);
    }

    [Fact]
    public async Task LateScanCannotReadMailAfterDisableAndReenable()
    {
        var feed = new Feed { Delay = new() };
        var mail = new Mail();
        var ui = SynchronizationContext.Current!;
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard, null, mail, feed, () => 1);
        await monitor.ApplyAsync(Selected(outlook: true), Persist);
        var pending = monitor.ScanCurrentNotificationsAsync();
        Assert.False(pending.IsCompleted);
        await monitor.ApplyAsync(Selected(), Persist);
        await monitor.ApplyAsync(Selected(outlook: true), Persist);
        int before = mail.Reads;
        feed.Delay.SetResult([]);
        await pending;
        Assert.Equal(before, mail.Reads);
        Assert.Null(monitor.LastCopiedCode);
    }

    [Fact]
    public async Task PausingOrRevokingAccessInvalidatesPendingApproval()
    {
        var feed = new Feed();
        var ui = SynchronizationContext.Current!;
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard, null, new Mail(), feed, () => 1);
        await monitor.ApplyAsync(Selected(other: true), Persist);
        int pending = 0, dismissed = 0;
        monitor.LockedCodeReceived += (_, _) => pending++;
        monitor.Invalidated += () => dismissed++;
        var sample = new NotificationCode("482910", null, "Windows");
        Assert.True(await monitor.CopyCandidateForTestAsync(sample));
        monitor.TogglePause();
        monitor.TogglePause();
        Assert.False(await monitor.CommitUnlockedCodeAsync(sample.Code, sample.Source, () => true));
        Assert.True(await monitor.CopyCandidateForTestAsync(sample));
        feed.Status = Access.Denied;
        Assert.False(await monitor.CommitUnlockedCodeAsync(sample.Code, sample.Source, () => true));
        Assert.False(await monitor.RecopyLastAsync());
        Assert.Equal(2, pending);
        Assert.Equal(2, dismissed);
    }

    [Fact]
    public void OtherAppsNeverBroadensDisabledCategories()
    {
        var p = Selected(other: true);
        Assert.False(NotificationMonitorService.SourceEnabled(p, true, false));
        Assert.False(NotificationMonitorService.SourceEnabled(p, false, true));
        Assert.True(NotificationMonitorService.SourceEnabled(p, false, false));
        p.WatchLocalOutlook = true;
        Assert.True(NotificationMonitorService.SourceEnabled(p, false, true));
        Assert.False(NotificationMonitorService.SourceEnabled(p, true, true));
        p.ConsentConfirmed = false;
        Assert.False(NotificationMonitorService.SourceEnabled(p, false, false));
    }

    [Fact]
    public async Task ClipboardReplacementDuringScanWins()
    {
        uint sequence = 1;
        var feed = new Feed { Delay = new() };
        var ui = SynchronizationContext.Current!;
        using var clipboard = new ClipboardService(ui);
        using var monitor = new NotificationMonitorService(ui, clipboard, null, new Mail(), feed, () => sequence);
        await monitor.ApplyAsync(Selected(other: true), Persist);
        var pending = monitor.ScanCurrentNotificationsAsync();
        sequence++;
        feed.Delay.SetResult([]);
        await pending;
        Assert.Contains("clipboard changed", monitor.LastStatusText);
        Assert.Null(monitor.LastCopiedCode);
    }

    [Fact]
    public void OrderedBatchAcceptsItsOwnEarlierWriteButNeverAnExternalReplacement()
    {
        Assert.True(NotificationMonitorService.CanFinishAutomaticRead(10, 11, 11, 100, 100));
        Assert.True(NotificationMonitorService.CanFinishAutomaticRead(10, 11, 11, 101, 100));
        Assert.False(NotificationMonitorService.CanFinishAutomaticRead(10, 12, 11, 101, 100));
        Assert.False(NotificationMonitorService.CanFinishAutomaticRead(10, 11, 11, 99, 100));
        Assert.False(NotificationMonitorService.CanFinishAutomaticRead(10, 0, 0, 101, 100));
    }
}
