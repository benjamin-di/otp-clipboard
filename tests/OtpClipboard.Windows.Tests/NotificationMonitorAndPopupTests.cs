using OtpClipboard.Desktop;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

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
                    GetState: () => new TrayMenuState("Test", null, false, true, false, true, true, false, false, false),
                    RecopyLast: () => { },
                    GrantNotificationAccess: () => { },
                    ScanNow: () => { },
                    TogglePhoneLinkOnly: () => { },
                    ToggleAllowLocalBridgePipe: () => { },
                    ToggleShowPopup: () => { },
                    ToggleAutoClearClipboard: () => { },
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
                    GetState: () => new TrayMenuState("Test", null, false, true, false, true, true, false, false, false),
                    RecopyLast: () => { },
                    GrantNotificationAccess: () => { },
                    ScanNow: () => { },
                    TogglePhoneLinkOnly: () => { },
                    ToggleAllowLocalBridgePipe: () => { },
                    ToggleShowPopup: () => { },
                    ToggleAutoClearClipboard: () => { },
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
}
