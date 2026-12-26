using OtpClipboard.Desktop;
using Xunit;

namespace OtpClipboard.Windows.Tests;

[Collection("WindowsClipboard")]
public class SettingsWindowTests
{
    private static SettingsModel SampleFirstRunModel(bool accessDenied = false) => new(
        FirstRun: true,
        Phone: true,
        Outlook: false,
        OtherApps: false,
        Bridge: false,
        RequireUnlock: false,
        ShowPopup: true,
        AutoClear: true,
        StartWithWindows: false,
        CanChangeStartup: true,
        Status: accessDenied ? "Notification access denied." : "Choose your sources.",
        AccessDenied: accessDenied);

    private static void RunOnSta(Action<DesktopHostWindow, BackgroundDispatcher> testBody)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var host = new DesktopHostWindow();
                testBody(host, dispatcher);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA UI test thread timed out.");
        if (failure is not null)
            throw failure;
    }

    private static void PumpUntil(
        DesktopHostWindow host,
        BackgroundDispatcher dispatcher,
        SettingsWindow window,
        Func<bool> condition,
        int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            dispatcher.Drain();
            while (NativeMethods.PeekMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
            {
                if (msg.Message == NativeMethods.WM_QUIT) break;
                if (!window.Preprocess(ref msg))
                {
                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }
            }
            if (!condition()) Thread.Sleep(10);
        }
    }

    [Fact]
    public void ShowFocusesWithoutOverwritingEditsAndCloseBeforeSaveHasNoSideEffects()
    {
        RunOnSta((host, dispatcher) =>
        {
            int saveCalls = 0;
            int closedCalls = 0;
            int privacyCalls = 0;

            using var window = new SettingsWindow(
                save: m => { saveCalls++; return Task.FromResult(m); },
                closed: () => closedCalls++,
                openPrivacySettings: () => privacyCalls++);

            Assert.False(window.IsVisible);
            window.Show(SampleFirstRunModel());
            Assert.True(window.IsVisible);

            // Toggle Outlook on in the real Win32 checkbox.
            window.ClickControl(SettingsLayout.IdOutlookCheck);
            Assert.True(window.IsCheckboxChecked(SettingsLayout.IdOutlookCheck));

            // Calling Show again while visible must focus without overwriting user edits.
            window.Show(SampleFirstRunModel() with { Phone = false, Outlook = false });
            Assert.True(window.IsVisible);
            Assert.True(window.IsCheckboxChecked(SettingsLayout.IdPhoneCheck));
            Assert.True(window.IsCheckboxChecked(SettingsLayout.IdOutlookCheck));

            // Closing before Save invokes closed with zero side effects.
            window.ClickControl(SettingsLayout.IdCloseButton);
            Assert.False(window.IsVisible);
            Assert.Equal(1, closedCalls);
            Assert.Equal(0, saveCalls);
            Assert.Equal(0, privacyCalls);
        });
    }

    [Fact]
    public void TrySamplePopulatesInWindowEditWith482910AndLeavesClipboardUntouched()
    {
        RunOnSta((host, dispatcher) =>
        {
            int saveCalls = 0;
            using var window = new SettingsWindow(
                save: m => { saveCalls++; return Task.FromResult(m); },
                closed: () => { },
                openPrivacySettings: () => { });

            window.Show(SampleFirstRunModel());
            uint seqBefore = NativeMethods.GetClipboardSequenceNumber();

            window.ClickControl(SettingsLayout.IdTrySampleButton);

            Assert.True(window.IsControlVisible(SettingsLayout.IdSampleEdit));
            Assert.Equal("482910", window.GetControlText(SettingsLayout.IdSampleEdit));
            Assert.Equal(seqBefore, NativeMethods.GetClipboardSequenceNumber());
            Assert.Equal(0, saveCalls);
        });
    }

    [Fact]
    public void SaveUpdatesRefreshedDenialStateLeavesWindowOpenAndAllowsOpeningPrivacySettings()
    {
        RunOnSta((host, dispatcher) =>
        {
            int privacyCalls = 0;
            SettingsModel? submitted = null;

            using var window = new SettingsWindow(
                save: model =>
                {
                    submitted = model;
                    return Task.FromResult(model with
                    {
                        FirstRun = false,
                        AccessDenied = true,
                        Status = "Notification access denied by Windows.",
                    });
                },
                closed: () => { },
                openPrivacySettings: () => privacyCalls++);

            window.Show(SampleFirstRunModel());
            Assert.False(window.IsControlVisible(SettingsLayout.IdOpenPrivacyButton));

            window.ClickControl(SettingsLayout.IdSaveButton);
            PumpUntil(host, dispatcher, window, () => window.ActiveSaveTask.IsCompleted);

            Assert.NotNull(submitted);
            Assert.True(window.IsVisible);
            Assert.True(window.IsControlVisible(SettingsLayout.IdOpenPrivacyButton));
            Assert.True(window.IsControlEnabled(SettingsLayout.IdOpenPrivacyButton));
            Assert.Contains("denied", window.GetControlText(SettingsLayout.IdStatusLabel), StringComparison.OrdinalIgnoreCase);

            window.ClickControl(SettingsLayout.IdOpenPrivacyButton);
            Assert.Equal(1, privacyCalls);
        });
    }

    [Fact]
    public void SaveExceptionDisplaysSafeMessagePreservesEditsAndSupportsRetry()
    {
        RunOnSta((host, dispatcher) =>
        {
            int attempts = 0;
            using var window = new SettingsWindow(
                save: model =>
                {
                    attempts++;
                    if (attempts == 1)
                        return Task.FromException<SettingsModel>(new IOException("Disk is full. Try again."));
                    return Task.FromResult(model with { FirstRun = false, Status = "Saved successfully." });
                },
                closed: () => { },
                openPrivacySettings: () => { });

            window.Show(SampleFirstRunModel());
            window.ClickControl(SettingsLayout.IdOutlookCheck);
            window.ClickControl(SettingsLayout.IdSaveButton);
            PumpUntil(host, dispatcher, window, () => window.ActiveSaveTask.IsCompleted);

            Assert.True(window.IsVisible);
            Assert.True(window.IsCheckboxChecked(SettingsLayout.IdOutlookCheck));
            Assert.Contains("Disk is full", window.GetControlText(SettingsLayout.IdStatusLabel));
            Assert.True(window.IsControlEnabled(SettingsLayout.IdSaveButton));

            // Retry via save button succeeds and leaves window open with updated status.
            window.ClickControl(SettingsLayout.IdSaveButton);
            PumpUntil(host, dispatcher, window, () => attempts == 2 && window.ActiveSaveTask.IsCompleted);

            Assert.True(window.IsVisible);
            Assert.Contains("Saved successfully", window.GetControlText(SettingsLayout.IdStatusLabel));
        });
    }

    [Fact]
    public void AdvancedSourcesRequireExplicitConfirmationBeforeSaveIsEnabled()
    {
        RunOnSta((host, dispatcher) =>
        {
            using var window = new SettingsWindow(
                save: m => Task.FromResult(m),
                closed: () => { },
                openPrivacySettings: () => { });

            window.Show(SampleFirstRunModel());
            Assert.True(window.IsControlEnabled(SettingsLayout.IdSaveButton));
            Assert.False(window.IsControlVisible(SettingsLayout.IdAdvancedConfirmCheck));

            window.ClickControl(SettingsLayout.IdOtherAppsCheck);
            Assert.True(window.IsControlVisible(SettingsLayout.IdAdvancedConfirmCheck));
            Assert.False(window.IsControlEnabled(SettingsLayout.IdSaveButton));

            window.ClickControl(SettingsLayout.IdAdvancedConfirmCheck);
            Assert.True(window.IsControlEnabled(SettingsLayout.IdSaveButton));
        });
    }
}
