using OtpClipboard.Desktop;
using OtpClipboard.Services;
using Windows.UI.Notifications.Management;

namespace OtpClipboard;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\OtpClipboard.SingleInstance.v1";

    [STAThread]
    private static void Main()
    {
        using var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew) return;

        using var dispatcher = new BackgroundDispatcher();
        SynchronizationContext.SetSynchronizationContext(dispatcher);

        using var hostWindow = new DesktopHostWindow();
        using var clipboard = new ClipboardService(dispatcher);
        using var monitor = new NotificationMonitorService(dispatcher, clipboard);
        IUnlockVerifier unlockVerifier = new WindowsHelloVerifier();

        StartupStatus startupStatus = new(null, false, "Checking startup task…");
        bool exiting = false;

        DesktopIntegration? desktop = null;

        string FormatTrayStatus()
        {
            string? diag = monitor.FormatDiagnosticSummary();
            return diag is null ? monitor.LastStatusText : $"{monitor.LastStatusText} · {diag}";
        }

        TrayMenuState GetMenuState() => new(
            StatusHeader: FormatTrayStatus(),
            RecopyMaskedCode: monitor.LastCopiedMasked,
            NeedsNotificationAccess: monitor.AccessStatus != UserNotificationListenerAccessStatus.Allowed,
            PhoneLinkOnly: monitor.Preferences.PhoneLinkOnly,
            WatchLocalOutlook: monitor.Preferences.WatchLocalOutlook,
            AllowLocalBridgePipe: monitor.Preferences.AllowLocalBridgePipe,
            ShowPopup: monitor.Preferences.ShowPopup,
            AutoClearClipboard: monitor.Preferences.AutoClearClipboard,
            RequireUnlock: monitor.Preferences.RequireUnlock,
            StartWithWindows: startupStatus.IsEnabled,
            CanChangeStartup: startupStatus.CanChange,
            IsPaused: monitor.IsPaused);

        async Task RefreshStartupAsync()
        {
            startupStatus = await StartupService.QueryAsync();
        }

        async Task ToggleStartupAsync()
        {
            bool target = startupStatus.IsEnabled != true;
            startupStatus = await StartupService.SetEnabledAsync(target);
        }

        var actions = new TrayMenuActions(
            GetState: GetMenuState,
            RecopyLast: () => BackgroundWork.Run("RecopyLast", monitor.RecopyLastAsync),
            GrantNotificationAccess: () => BackgroundWork.Run("GrantNotificationAccess", monitor.RequestAccessAsync),
            ScanNow: () => BackgroundWork.Run("ScanNow", monitor.ScanCurrentNotificationsAsync),
            TogglePhoneLinkOnly: () => BackgroundWork.Run("TogglePhoneLinkOnly", () => monitor.SetPhoneLinkOnlyAsync(!monitor.Preferences.PhoneLinkOnly)),
            ToggleWatchLocalOutlook: () => BackgroundWork.Run("ToggleWatchLocalOutlook", () => monitor.SetWatchLocalOutlookAsync(!monitor.Preferences.WatchLocalOutlook)),
            ToggleAllowLocalBridgePipe: () => BackgroundWork.Run("ToggleAllowLocalBridgePipe", () => monitor.SetAllowLocalBridgePipeAsync(!monitor.Preferences.AllowLocalBridgePipe)),
            ToggleShowPopup: () => BackgroundWork.Run("ToggleShowPopup", () => monitor.SetShowPopupAsync(!monitor.Preferences.ShowPopup)),
            ToggleAutoClearClipboard: () => BackgroundWork.Run("ToggleAutoClearClipboard", () => monitor.SetAutoClearClipboardAsync(!monitor.Preferences.AutoClearClipboard)),
            ToggleRequireUnlock: () => BackgroundWork.Run("ToggleRequireUnlock", () => monitor.SetRequireUnlockAsync(!monitor.Preferences.RequireUnlock)),
            ToggleStartWithWindows: () => BackgroundWork.Run("ToggleStartWithWindows", ToggleStartupAsync),
            TogglePause: () => monitor.TogglePause(),
            Exit: () =>
            {
                if (exiting) return;
                exiting = true;
                hostWindow.PostClose();
            });

        desktop = new DesktopIntegration(hostWindow.Handle, actions);
        try
        {
            desktop.SessionLockChanged += monitor.SetSessionLocked;
            if (NativeMethods.IsCurrentSessionLocked())
                monitor.SetSessionLocked(true);
            monitor.StateChanged += () => desktop.UpdateTrayTooltip(FormatTrayStatus());
            monitor.CodeCopied += (code, source) =>
            {
                var (shown, reason) = desktop.ShowCode(code, $"{source} · Copied");
                monitor.RecordPopupOutcome(shown, reason);
            };
            monitor.LockedCodeReceived += (code, source) =>
            {
                var (shown, reason) = desktop.ShowLockedCode(code, source, async (parentHwnd, lockedCode, lockedSource) =>
                {
                    UnlockOutcome outcome = await unlockVerifier.RequestUnlockAsync(
                        parentHwnd,
                        $"Unlock verification code ({lockedSource})");
                    if (outcome != UnlockOutcome.Verified)
                        return false;
                    return await monitor.CommitUnlockedCodeAsync(lockedCode, lockedSource);
                });
                monitor.RecordPopupOutcome(shown, reason);
            };

            dispatcher.Post(_ => BackgroundWork.Run("Initialization", async () =>
            {
                await monitor.InitializeAsync();
                await RefreshStartupAsync();
                desktop.UpdateTrayTooltip(FormatTrayStatus());
            }), null);

            while (hostWindow.PumpPendingMessages())
            {
                dispatcher.Drain();
                if (!hostWindow.PumpPendingMessages()) break;
                hostWindow.WaitForMessage(dispatcher.WaitHandle);
            }
        }
        finally
        {
            desktop.Dispose();
        }
    }
}
