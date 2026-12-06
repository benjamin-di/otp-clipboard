using OtpClipboard.Desktop;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

[Collection("WindowsClipboard")]
public class NotificationMonitorAndPopupTests
{
    [Fact]
    public void RaiseCodeCopiedFromBackgroundThreadMarshalsToStaUiThreadAndShowsPopup()
    {
        Exception? threadFailure = null;
        int uiThreadId = 0;
        int callbackThreadId = 0;
        bool shown = false;
        string? failureReason = "not-called";
        bool popupVisible = false;
        string? recordedOutcome = null;

        var staThread = new Thread(() =>
        {
            try
            {
                uiThreadId = Environment.CurrentManagedThreadId;
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var hostWindow = new DesktopHostWindow();
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                var actions = new TrayMenuActions(
                    GetState: () => new TrayMenuState("Test", null, false, true, true, false, true, true, false, false, false, false),
                    RecopyLast: () => { },
                    GrantNotificationAccess: () => { },
                    ScanNow: () => { },
                    TogglePhoneLinkOnly: () => { },
                    ToggleWatchLocalOutlook: () => { },
                    ToggleAllowLocalBridgePipe: () => { },
                    ToggleShowPopup: () => { },
                    ToggleAutoClearClipboard: () => { },
                    ToggleRequireUnlock: () => { },
                    ToggleStartWithWindows: () => { },
                    TogglePause: () => { },
                    Exit: () => { });

                using var desktop = new DesktopIntegration(hostWindow.Handle, actions);
                using var done = new ManualResetEventSlim(false);

                monitor.CodeCopied += (code, source) =>
                {
                    callbackThreadId = Environment.CurrentManagedThreadId;
                    (shown, failureReason) = desktop.ShowCode(code, $"{source} · Copied");
                    popupVisible = desktop.IsPopupVisible;
                    monitor.RecordPopupOutcome(shown, failureReason);
                    recordedOutcome = monitor.LastPopupOutcome;
                    done.Set();
                };

                // Simulate a UIA/background worker thread triggering CodeCopied.
                Task.Run(() => monitor.RaiseCodeCopied("482910", "Phone Link")).GetAwaiter().GetResult();

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!done.IsSet && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    hostWindow.PumpPendingMessages();
                    if (!done.IsSet) Thread.Sleep(10);
                }

                Assert.True(done.IsSet, "Expected CodeCopied callback to run on STA UI context.");
            }
            catch (Exception ex)
            {
                threadFailure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(10)), "STA test thread timed out.");

        if (threadFailure is not null)
            throw threadFailure;

        Assert.Equal(uiThreadId, callbackThreadId);
        Assert.True(shown, $"Expected popup to show, but got failure: {failureReason}");
        Assert.Null(failureReason);
        Assert.True(popupVisible);
        Assert.Equal("Popup OK", recordedOutcome);
    }

    [Fact]
    public void ShowCodeThrowsInvalidOperationExceptionWhenCalledOffUiThread()
    {
        Exception? offThreadException = null;
        Exception? staException = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var hostWindow = new DesktopHostWindow();
                var actions = new TrayMenuActions(
                    GetState: () => new TrayMenuState("Test", null, false, true, true, false, true, true, false, false, false, false),
                    RecopyLast: () => { },
                    GrantNotificationAccess: () => { },
                    ScanNow: () => { },
                    TogglePhoneLinkOnly: () => { },
                    ToggleWatchLocalOutlook: () => { },
                    ToggleAllowLocalBridgePipe: () => { },
                    ToggleShowPopup: () => { },
                    ToggleAutoClearClipboard: () => { },
                    ToggleRequireUnlock: () => { },
                    ToggleStartWithWindows: () => { },
                    TogglePause: () => { },
                    Exit: () => { });

                using var desktop = new DesktopIntegration(hostWindow.Handle, actions);
                offThreadException = Task.Run(() =>
                {
                    try
                    {
                        desktop.ShowCode("482910", "Phone Link · Copied");
                        return (Exception?)null;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                }).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(10)), "STA test thread timed out.");

        if (staException is not null)
            throw staException;

        Assert.IsType<InvalidOperationException>(offThreadException);
    }

    [Fact]
    public void ComputePollIntervalUsesFast1000MsAndBacksOffTo10Seconds()
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(1000),
            NotificationMonitorService.ComputePollInterval(readSucceeded: true, phoneLinkRunning: true, TimeSpan.Zero));

        Assert.Equal(
            TimeSpan.FromSeconds(10),
            NotificationMonitorService.ComputePollInterval(readSucceeded: false, phoneLinkRunning: false, TimeSpan.Zero));

        Assert.Equal(
            TimeSpan.FromMilliseconds(1000),
            NotificationMonitorService.ComputePollInterval(readSucceeded: false, phoneLinkRunning: true, TimeSpan.FromSeconds(2)));

        Assert.Equal(
            TimeSpan.FromSeconds(10),
            NotificationMonitorService.ComputePollInterval(readSucceeded: false, phoneLinkRunning: true, TimeSpan.FromSeconds(5)));

        Assert.Equal(
            TimeSpan.FromMilliseconds(1000),
            NotificationMonitorService.ComputePollInterval(readSucceeded: true, phoneLinkRunning: true, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void DebounceAndPollTimingsMeetLowLatencyTargets()
    {
        Assert.True(NotificationMonitorService.UiaDebounceDelay <= TimeSpan.FromMilliseconds(15));
        Assert.True(NotificationMonitorService.FallbackDebounceDelay <= TimeSpan.FromMilliseconds(25));
        Assert.Equal(TimeSpan.FromMilliseconds(1000), NotificationMonitorService.UiaPollFastInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), NotificationMonitorService.UiaPollBackoffInterval);
        Assert.Equal(PhoneLinkNotificationReader.ReattachInterval, NotificationMonitorService.UiaPollBackoffInterval);
        Assert.Equal(3, PhoneLinkNotificationReader.FastPollMaxCards);
    }

    [Fact]
    public void DiagnosticSummaryReportsOutcomeWithoutExposingOtpDigits()
    {
        using var dispatcher = new BackgroundDispatcher();
        using var clipboard = new ClipboardService(dispatcher);
        using var monitor = new NotificationMonitorService(dispatcher, clipboard);

        Assert.Null(monitor.FormatDiagnosticSummary());

        monitor.RecordPopupOutcome(shown: true);
        Assert.Equal("Popup OK", monitor.FormatDiagnosticSummary());

        monitor.RecordPopupOutcome(shown: false, failureReason: "SetTimer failed");
        string? summary = monitor.FormatDiagnosticSummary();
        Assert.NotNull(summary);
        Assert.Contains("Popup failed (SetTimer failed)", summary);
        Assert.DoesNotContain("482910", summary);
    }

    [Fact]
    public void SessionLockWipesLastCopiedCodeAndRejectsBridgeIngestUntilUnlock()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                monitor.Preferences.ShowPopup = false;

                Task work = Task.Run(async () =>
                {
                    string first = await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest(Source: "iPhone", Text: null, Code: "482910"));
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, first);
                    Assert.Equal("482910", monitor.LastCopiedCode);

                    monitor.SetSessionLocked(true);
                    Assert.True(monitor.IsSessionLocked);
                    Assert.Null(monitor.LastCopiedCode);

                    string whileLocked = await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest(Source: "iPhone", Text: null, Code: "739204"));
                    Assert.Equal(Core.LocalBridgeProtocol.ResponsePaused, whileLocked);
                    Assert.Null(monitor.LastCopiedCode);

                    monitor.SetSessionLocked(false);
                    Assert.False(monitor.IsSessionLocked);

                    string afterUnlock = await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest(Source: "iPhone", Text: null, Code: "739204"));
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, afterUnlock);
                    Assert.Equal("739204", monitor.LastCopiedCode);
                });

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!work.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
                    {
                        NativeMethods.TranslateMessage(ref msg);
                        NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(10);
                }
                dispatcher.Drain();
                Assert.True(work.IsCompleted, "Session lock test timed out.");
                work.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(15)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public void AutoClearElapsedWipesLastCopiedCodeFromMemory()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher, autoClearDelay: TimeSpan.FromMilliseconds(150));
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                monitor.Preferences.ShowPopup = false;
                monitor.Preferences.AutoClearClipboard = true;

                Task work = Task.Run(async () =>
                {
                    string res = await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest(Source: "iPhone", Text: null, Code: "519304"));
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, res);
                    Assert.Equal("519304", monitor.LastCopiedCode);
                });

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((!work.IsCompleted || monitor.LastCopiedCode is not null) && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
                    {
                        NativeMethods.TranslateMessage(ref msg);
                        NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(15);
                }

                Assert.True(work.IsCompleted, "Ingest work timed out.");
                work.GetAwaiter().GetResult();
                Assert.Null(monitor.LastCopiedCode);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(10)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public void RequireUnlockWithholdsClipboardUntilApprovedAndWipesOnCancel()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var hostWindow = new DesktopHostWindow();
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                monitor.Preferences.ShowPopup = false; // Even with ShowPopup=false, RequireUnlock still raises locked popup
                monitor.Preferences.RequireUnlock = true;

                var actions = new TrayMenuActions(
                    GetState: () => new TrayMenuState("Test", null, false, true, true, false, false, true, true, false, false, false),
                    RecopyLast: () => { },
                    GrantNotificationAccess: () => { },
                    ScanNow: () => { },
                    TogglePhoneLinkOnly: () => { },
                    ToggleWatchLocalOutlook: () => { },
                    ToggleAllowLocalBridgePipe: () => { },
                    ToggleShowPopup: () => { },
                    ToggleAutoClearClipboard: () => { },
                    ToggleRequireUnlock: () => { },
                    ToggleStartWithWindows: () => { },
                    TogglePause: () => { },
                    Exit: () => { });

                using var desktop = new DesktopIntegration(hostWindow.Handle, actions);
                bool nextUnlockSucceeds = false;
                var lockedShown = new ManualResetEventSlim(false);

                monitor.LockedCodeReceived += (code, source) =>
                {
                    var (shown, _) = desktop.ShowLockedCode(code, source, async (_, lockedCode, lockedSource) =>
                    {
                        if (!nextUnlockSucceeds) return false;
                        return await monitor.CommitUnlockedCodeAsync(lockedCode, lockedSource);
                    });
                    Assert.True(shown);
                    lockedShown.Set();
                };

                // 1. Canceled unlock must leave LastCopiedCode null and dismiss card.
                Task t1 = Task.Run(() => monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest("iPhone", null, "618293")));
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((!t1.IsCompleted || !lockedShown.IsSet) && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    hostWindow.PumpPendingMessages();
                    Thread.Sleep(10);
                }
                Assert.True(t1.IsCompleted && lockedShown.IsSet);
                Assert.Null(monitor.LastCopiedCode);
                Assert.True(desktop.IsPopupVisible);
                Assert.True(desktop.IsPopupLocked);

                Task cancelTask = desktop.TriggerUnlockAsync();
                while (!cancelTask.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    hostWindow.PumpPendingMessages();
                    Thread.Sleep(10);
                }
                cancelTask.GetAwaiter().GetResult();
                Assert.False(desktop.IsPopupVisible);
                Assert.Null(monitor.LastCopiedCode);

                // 2. Approved unlock must copy to clipboard, set LastCopiedCode, and reveal card.
                lockedShown.Reset();
                nextUnlockSucceeds = true;
                Task t2 = Task.Run(() => monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest("iPhone", null, "729304")));
                deadline = DateTime.UtcNow.AddSeconds(5);
                while ((!t2.IsCompleted || !lockedShown.IsSet) && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    hostWindow.PumpPendingMessages();
                    Thread.Sleep(10);
                }
                Assert.True(t2.IsCompleted && lockedShown.IsSet);
                Assert.Null(monitor.LastCopiedCode);
                Assert.True(desktop.IsPopupLocked);

                Task approveTask = desktop.TriggerUnlockAsync();
                while (!approveTask.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    hostWindow.PumpPendingMessages();
                    Thread.Sleep(10);
                }
                approveTask.GetAwaiter().GetResult();
                Assert.True(desktop.IsPopupVisible);
                Assert.False(desktop.IsPopupLocked);
                Assert.Equal("729304", monitor.LastCopiedCode);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(15)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public void LocalOutlookCandidateBypassesRequireUnlockAndCopiesDirectly()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                monitor.Preferences.ShowPopup = true;
                monitor.Preferences.RequireUnlock = true;

                string? unlockedCode = null;
                string? unlockedSource = null;
                bool lockedRaised = false;
                monitor.CodeCopied += (code, source) =>
                {
                    unlockedCode = code;
                    unlockedSource = source;
                };
                monitor.LockedCodeReceived += (_, _) => lockedRaised = true;

                var outlookCandidate = new Core.NotificationCode(
                    "849201",
                    DateTimeOffset.Now,
                    Core.NotificationSource.OutlookDisplayName,
                    bypassUnlockGate: true);

                Task<bool> copyTask = Task.Run(() => monitor.CopyCandidateForTestAsync(outlookCandidate, showPopup: true, trigger: "Outlook-COM"));
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!copyTask.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
                    {
                        NativeMethods.TranslateMessage(ref msg);
                        NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(10);
                }
                dispatcher.Drain();

                Assert.True(copyTask.IsCompleted, "Outlook direct-copy test timed out.");
                Assert.True(copyTask.GetAwaiter().GetResult());
                Assert.False(lockedRaised);
                Assert.Equal("849201", monitor.LastCopiedCode);
                Assert.Equal("849201", unlockedCode);
                Assert.Equal("Outlook", unlockedSource);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(15)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public async Task ClassicOutlookReaderDisposesCleanlyWithoutBackgroundCrash()
    {
        using var reader = new ClassicOutlookReader();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _ = await reader.ReadRecentInboxAsync(DateTimeOffset.Now, 1, isSeen: null, cts.Token);
    }

    [Fact]
    public void ParseTableReceivedTimeTreatsUnspecifiedAsUtc()
    {
        var rawUtc = new DateTime(2026, 12, 6, 2, 15, 0, DateTimeKind.Unspecified);
        DateTimeOffset parsed = ClassicOutlookReader.ParseTableReceivedTime(rawUtc);
        Assert.Equal(TimeSpan.Zero, parsed.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 2, 15, 0, TimeSpan.Zero), parsed);
    }

    [Fact]
    public void UnlockLeaseFailsClosedWithoutHashAndGrantsSingleUseWhenTokenMatches()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard);
                monitor.Preferences.ShowPopup = false;
                monitor.Preferences.RequireUnlock = true;

                string token = "WoodUnlockToken-0123456789ABCDEF";
                string tokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

                int lockedCount = 0;
                monitor.LockedCodeReceived += (_, _) => lockedCount++;

                Task work = Task.Run(async () =>
                {
                    var unlockReq = new Core.LocalBridgeRequest("op-autofill", null, null, Core.LocalBridgeProtocol.ActionUnlock, token, 60);

                    // Fail closed when UnlockTokenHash is unset
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseRejected, await monitor.IngestFromLocalBridgeAsync(unlockReq));

                    monitor.Preferences.UnlockTokenHash = tokenHash;

                    // Reject wrong token
                    var badReq = new Core.LocalBridgeRequest("op-autofill", null, null, Core.LocalBridgeProtocol.ActionUnlock, "WrongToken-0123456789ABCDEF0000", 60);
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseRejected, await monitor.IngestFromLocalBridgeAsync(badReq));

                    // Grant single-use lease with valid token
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, await monitor.IngestFromLocalBridgeAsync(unlockReq));

                    // First OTP consumes lease and copies immediately (no LockedCodeReceived)
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest("iPhone", null, "519204")));
                    Assert.Equal("519204", monitor.LastCopiedCode);
                    Assert.Equal(0, lockedCount);

                    // Second OTP is locked again (single-use lease exhausted)
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest("iPhone", null, "628315")));
                    Assert.Equal("519204", monitor.LastCopiedCode);
                    Assert.Equal(1, lockedCount);

                    // Session lock revokes any active lease
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, await monitor.IngestFromLocalBridgeAsync(unlockReq));
                    monitor.SetSessionLocked(true);
                    monitor.SetSessionLocked(false);
                    Assert.Equal(Core.LocalBridgeProtocol.ResponseOk, await monitor.IngestFromLocalBridgeAsync(new Core.LocalBridgeRequest("iPhone", null, "739426")));
                    Assert.Equal(2, lockedCount);
                });

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!work.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
                    {
                        NativeMethods.TranslateMessage(ref msg);
                        NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(10);
                }
                dispatcher.Drain();
                Assert.True(work.IsCompletedSuccessfully, work.Exception?.ToString() ?? "Work did not complete.");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(15)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }
}
