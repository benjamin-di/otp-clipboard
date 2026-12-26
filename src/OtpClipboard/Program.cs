using System.Diagnostics;
using System.Runtime.InteropServices;
using OtpClipboard.Desktop;
using OtpClipboard.Services;
using Windows.ApplicationModel;

namespace OtpClipboard;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\OtpClipboard.SingleInstance.v1";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    internal static void OpenLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { BackgroundWork.Report("Open help or Windows settings", ex); }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        bool startup = args is ["--startup"];
        string family;
        try { family = Package.Current.Id.FamilyName; }
        catch
        {
            MessageBox(0, "Open OTP Clipboard from Start after installing the Windows package.", "OTP Clipboard", 0x30);
            return;
        }

        // The mutex also excludes legacy builds. A secondary process can only
        // ask the same package family to show settings, never change preferences.
        string signalName = $@"Local\OtpClipboard.ShowSettings.{family}";
        using var instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool first);
        if (!first)
        {
            if (startup) return;
            for (int i = 0; i < 10; i++)
            {
                if (EventWaitHandle.TryOpenExisting(signalName, out var existing))
                {
                    using (existing)
                    {
                        var host = FindWindow("OtpClipboard.DesktopHost", "OTP Clipboard Host");
                        if (host != 0 && NativeMethods.GetWindowThreadProcessId(host, out uint pid) != 0)
                            AllowSetForegroundWindow(pid);
                        existing.Set();
                    }
                    return;
                }
                Thread.Sleep(50);
            }
            MessageBox(0, "Another edition of OTP Clipboard is running. Exit it from the tray, then open this edition again. Each edition has separate settings.", "OTP Clipboard", 0x40);
            return;
        }

        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        using var dispatcher = new BackgroundDispatcher();
        SynchronizationContext.SetSynchronizationContext(dispatcher);
        using var hostWindow = new DesktopHostWindow();
        using var clipboard = new ClipboardService(dispatcher);
        using var monitor = new NotificationMonitorService(dispatcher, clipboard);
        IUnlockVerifier unlockVerifier = new WindowsHelloVerifier();
        StartupStatus startupStatus = new(null, false, "Checking startup task…");
        bool initialized = false;
        bool showOnReady = !startup;

        SettingsModel Model(string? status = null)
        {
            var p = monitor.Preferences;
            return new(!p.ConsentConfirmed, p.WatchPhone, p.WatchLocalOutlook,
                p.WatchOtherApps, p.AllowLocalBridgePipe, p.RequireUnlock, p.ShowPopup,
                p.AutoClearClipboard, startupStatus.IsEnabled == true, startupStatus.CanChange,
                status ?? monitor.LastStatusText, monitor.NeedsAccess);
        }

        async Task<SettingsModel> SaveAsync(SettingsModel draft)
        {
            var next = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = draft.Phone,
                WatchLocalOutlook = draft.Outlook,
                WatchOtherApps = draft.OtherApps,
                AllowLocalBridgePipe = draft.Bridge,
                RequireUnlock = draft.RequireUnlock,
                ShowPopup = draft.ShowPopup,
                AutoClearClipboard = draft.AutoClear,
                UnlockTokenHash = monitor.Preferences.UnlockTokenHash
            };
            await monitor.ApplyAsync(next);
            bool changing = draft.CanChangeStartup && draft.StartWithWindows != startupStatus.IsEnabled;
            if (changing) await StartupService.SetEnabledAsync(draft.StartWithWindows);
            startupStatus = await StartupService.QueryAsync();
            return changing && startupStatus.IsEnabled != draft.StartWithWindows
                ? Model($"Sources saved. Windows did not change startup. {startupStatus.Message}")
                : Model();
        }

        using var settings = new SettingsWindow(SaveAsync, () =>
        {
            if (!monitor.Preferences.ConsentConfirmed) hostWindow.PostClose();
        }, () => OpenLink("ms-settings:privacy-notifications"));

        void Refresh()
        {
            monitor.RefreshAccess();
            settings.UpdateAccess(monitor.LastStatusText, monitor.NeedsAccess);
        }

        void ShowSettings()
        {
            if (!initialized) { showOnReady = true; return; }
            Refresh();
            settings.Show(Model());
        }

        string FormatTrayStatus()
        {
            string? diag = monitor.FormatDiagnosticSummary();
            return diag is null ? monitor.LastStatusText : $"{monitor.LastStatusText} · {diag}";
        }

        var actions = new TrayMenuActions(
            GetState: () => new(FormatTrayStatus(), monitor.LastCopiedMasked, monitor.CanScan, monitor.IsPaused),
            RecopyLast: () => BackgroundWork.Run("RecopyLast", monitor.RecopyLastAsync),
            Settings: ShowSettings,
            ScanNow: () => BackgroundWork.Run("ScanNow", monitor.ScanCurrentNotificationsAsync),
            TogglePause: () => { monitor.TogglePause(); Refresh(); },
            Exit: hostWindow.PostClose);

        using var desktop = new DesktopIntegration(hostWindow.Handle, actions);
        desktop.SessionLockChanged += monitor.SetSessionLocked;
        desktop.RefreshRequested += Refresh;
        settings.Activated += Refresh;
        if (NativeMethods.IsCurrentSessionLocked()) monitor.SetSessionLocked(true);
        monitor.StateChanged += () => desktop.UpdateTrayTooltip(FormatTrayStatus());
        monitor.Invalidated += desktop.DismissPopup;
        desktop.CardDismissed += monitor.DiscardApproval;
        monitor.CodeCopied += (code, source) =>
        {
            var (shown, reason) = desktop.ShowCode(code, $"{source} · Copied");
            monitor.RecordPopupOutcome(shown, reason);
        };
        monitor.LockedCodeReceived += (code, source) =>
        {
            long generation = 0;
            var (shown, reason) = desktop.ShowLockedCode(code, source, async (parent, lockedCode, lockedSource) =>
            {
                bool Current() => desktop.IsPopupLocked && desktop.CardGeneration == generation;
                uint sequence = NativeMethods.GetClipboardSequenceNumber();
                var outcome = await unlockVerifier.RequestUnlockAsync(parent, $"Unlock verification code ({lockedSource})");
                if (!Current()) return false;
                if (outcome == UnlockOutcome.Unavailable)
                    MessageBox(0, "Windows Hello is unavailable. Set it up under Accounts → Sign-in options. Protected codes remain blocked.", "OTP Clipboard", 0x30);
                return outcome == UnlockOutcome.Verified && await monitor.CommitUnlockedCodeAsync(
                    lockedCode, lockedSource, () => Current() && sequence == NativeMethods.GetClipboardSequenceNumber());
            });
            generation = desktop.CardGeneration;
            if (!shown) monitor.DiscardApproval();
            monitor.RecordPopupOutcome(shown, reason);
        };

        var registration = ThreadPool.RegisterWaitForSingleObject(signal,
            (_, _) => dispatcher.Post(_ => ShowSettings(), null), null, Timeout.Infinite, false);
        try
        {
            dispatcher.Post(_ => BackgroundWork.Run("Initialization", async () =>
            {
                await monitor.InitializeAsync();
                startupStatus = await StartupService.QueryAsync();
                initialized = true;
                if (showOnReady || !monitor.Preferences.ConsentConfirmed || !desktop.IsTrayAvailable)
                    ShowSettings();
            }), null);

            while (hostWindow.PumpPendingMessages(settings))
            {
                dispatcher.Drain();
                if (!hostWindow.PumpPendingMessages(settings)) break;
                hostWindow.WaitForMessage(dispatcher.WaitHandle);
            }
        }
        finally { registration.Unregister(null); }
    }
}
