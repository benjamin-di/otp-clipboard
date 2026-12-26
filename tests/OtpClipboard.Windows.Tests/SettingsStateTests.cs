using OtpClipboard.Desktop;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class SettingsStateTests
{
    private static SettingsModel FirstRunModel(
        bool phone = true,
        bool outlook = false,
        bool otherApps = false,
        bool bridge = false,
        bool canChangeStartup = true,
        bool accessDenied = false,
        string status = "Ready to set up.") => new(
        FirstRun: true,
        Phone: phone,
        Outlook: outlook,
        OtherApps: otherApps,
        Bridge: bridge,
        RequireUnlock: false,
        ShowPopup: true,
        AutoClear: true,
        StartWithWindows: false,
        CanChangeStartup: canChangeStartup,
        Status: status,
        AccessDenied: accessDenied);

    private static SettingsModel ExistingSettingsModel(
        bool phone = true,
        bool outlook = false,
        bool otherApps = false,
        bool bridge = false,
        bool requireUnlock = true,
        bool accessDenied = false,
        string status = "Monitoring active.") => new(
        FirstRun: false,
        Phone: phone,
        Outlook: outlook,
        OtherApps: otherApps,
        Bridge: bridge,
        RequireUnlock: requireUnlock,
        ShowPopup: true,
        AutoClear: true,
        StartWithWindows: true,
        CanChangeStartup: true,
        Status: status,
        AccessDenied: accessDenied);

    [Fact]
    public void FirstRunDisablesContinueWhenNoSourceIsSelected()
    {
        var state = new SettingsState();
        Assert.True(state.Open(FirstRunModel(phone: true)));
        Assert.True(state.CanSave);
        Assert.Equal("&Continue", state.SaveButtonText);

        state.SetPhone(false);
        Assert.False(state.HasAnySource);
        Assert.False(state.CanSave);
        Assert.Contains("Select at least one source", state.StatusBannerText);

        state.SetOutlook(true);
        Assert.True(state.HasAnySource);
        Assert.True(state.CanSave);
    }

    [Fact]
    public void SettingsModeAllowsDisablingAllSourcesWithClearStoppedState()
    {
        var state = new SettingsState();
        Assert.True(state.Open(ExistingSettingsModel(phone: true, outlook: false)));
        Assert.Equal("&Save", state.SaveButtonText);

        state.SetPhone(false);
        Assert.False(state.HasAnySource);
        Assert.True(state.CanSave);
        Assert.Contains("stopped", state.StatusBannerText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnablingOtherAppsOrBridgeRequiresExplicitConfirmation()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true));
        Assert.False(state.NeedsAdvancedConfirmation);
        Assert.True(state.CanSave);

        state.SetOtherApps(true);
        Assert.True(state.NeedsAdvancedConfirmation);
        Assert.False(state.AdvancedConfirmed);
        Assert.False(state.CanSave);

        state.SetAdvancedConfirmed(true);
        Assert.True(state.CanSave);

        // Newly enabling Bridge resets confirmation so the user explicitly confirms again.
        state.SetBridge(true);
        Assert.True(state.NeedsAdvancedConfirmation);
        Assert.False(state.AdvancedConfirmed);
        Assert.False(state.CanSave);

        state.SetAdvancedConfirmed(true);
        Assert.True(state.CanSave);

        // Turning both back off clears the confirmation requirement.
        state.SetOtherApps(false);
        state.SetBridge(false);
        Assert.False(state.NeedsAdvancedConfirmation);
        Assert.False(state.AdvancedConfirmed);
        Assert.True(state.CanSave);
    }

    [Fact]
    public void BridgeOnlyFirstRunPathWorksAfterExplicitConfirmation()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true));

        state.SetPhone(false);
        Assert.False(state.CanSave);

        state.SetBridge(true);
        Assert.True(state.HasAnySource);
        Assert.True(state.NeedsAdvancedConfirmation);
        Assert.False(state.CanSave);

        state.SetAdvancedConfirmed(true);
        Assert.True(state.CanSave);
    }

    [Fact]
    public void PreviouslyEnabledAdvancedSourceDoesNotRePromptWhenEditingOtherSettings()
    {
        var state = new SettingsState();
        state.Open(ExistingSettingsModel(phone: true, otherApps: true, bridge: false));

        Assert.False(state.NeedsAdvancedConfirmation);
        Assert.True(state.CanSave);

        state.SetShowPopup(false);
        Assert.False(state.NeedsAdvancedConfirmation);
        Assert.True(state.CanSave);

        // Newly enabling Bridge still requires confirmation.
        state.SetBridge(true);
        Assert.True(state.NeedsAdvancedConfirmation);
        Assert.False(state.CanSave);
    }

    [Fact]
    public void DirectOutlookExceptionAndClipboardScopeDisclosuresAreVisible()
    {
        Assert.Contains("skip Windows Hello", SettingsCopy.OutlookNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("local Outlook", SettingsCopy.RequireUnlockNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("replaces", SettingsCopy.ClipboardScopeNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("best-effort", SettingsCopy.ClipboardScopeNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("other apps", SettingsCopy.ClipboardScopeNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequireUnlockPreferenceIsPreservedWhenPhoneIsTurnedOff()
    {
        var state = new SettingsState();
        state.Open(ExistingSettingsModel(phone: true, requireUnlock: true));

        state.SetPhone(false);
        Assert.True(state.Draft.RequireUnlock);
    }

    [Fact]
    public void StartupCannotBeChangedWhenCanChangeStartupIsFalse()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(canChangeStartup: false));

        state.SetStartWithWindows(true);
        Assert.False(state.Draft.StartWithWindows);
    }

    [Fact]
    public void OpenWhileAlreadyVisiblePreservesInProgressEdits()
    {
        var state = new SettingsState();
        Assert.True(state.Open(ExistingSettingsModel(phone: true, outlook: false, status: "Initial")));

        state.SetOutlook(true);
        state.SetAutoClear(false);

        bool reloaded = state.Open(ExistingSettingsModel(phone: false, outlook: false, status: "External refresh"));
        Assert.False(reloaded);
        Assert.True(state.Draft.Phone);
        Assert.True(state.Draft.Outlook);
        Assert.False(state.Draft.AutoClear);
        Assert.Equal("Initial", state.Draft.Status);
    }

    [Fact]
    public void CloseAndReopenLoadsFreshModelAndClearsTransientState()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true));
        state.SetOutlook(true);
        state.TriggerSample();
        Assert.True(state.SampleVisible);

        state.Close();
        Assert.False(state.IsOpen);

        Assert.True(state.Open(ExistingSettingsModel(phone: false, outlook: false, status: "Stopped")));
        Assert.False(state.Draft.Phone);
        Assert.False(state.Draft.Outlook);
        Assert.False(state.SampleVisible);
        Assert.Equal(string.Empty, state.SampleFieldText);
        Assert.Null(state.ErrorMessage);
    }

    [Fact]
    public void TriggerSamplePopulatesInWindowSynthetic482910WithoutSideEffects()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel());

        Assert.False(state.SampleVisible);
        state.TriggerSample();

        Assert.True(state.SampleVisible);
        Assert.True(state.SampleInserted);
        Assert.Equal("482910", state.SampleFieldText);
        Assert.Contains("482 910", SettingsCopy.SampleCardHeader);
        Assert.Contains("not copied to clipboard", SettingsCopy.SampleCardHeader, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveAppliesRefreshedModelLeavesWindowOpenAndReflectsDenial()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true, outlook: false));
        state.SetOutlook(true);

        SettingsModel? received = null;
        bool saved = await state.SaveAsync(model =>
        {
            received = model;
            return Task.FromResult(model with
            {
                FirstRun = false,
                AccessDenied = true,
                Status = "Windows notification access was denied.",
            });
        });

        Assert.True(saved);
        Assert.NotNull(received);
        Assert.True(received!.Outlook);
        Assert.True(state.IsOpen);
        Assert.False(state.Draft.FirstRun);
        Assert.True(state.Draft.AccessDenied);
        Assert.Equal("Check &again", state.SaveButtonText);
        Assert.Contains("denied", state.StatusBannerText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveFailureShowsSafeErrorPreservesEditsAndAllowsRetry()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true));
        state.SetOutlook(true);

        int attempts = 0;
        bool firstResult = await state.SaveAsync(_ =>
        {
            attempts++;
            return Task.FromException<SettingsModel>(
                new InvalidOperationException("Could not write preferences file.\r\nCheck disk space."));
        });

        Assert.False(firstResult);
        Assert.True(state.IsOpen);
        Assert.True(state.Draft.Outlook);
        Assert.Equal("&Retry", state.SaveButtonText);
        Assert.Contains("Could not write preferences file.", state.StatusBannerText);
        Assert.DoesNotContain('\n', state.StatusBannerText);
        Assert.True(state.CanSave);

        bool retryResult = await state.SaveAsync(model =>
        {
            attempts++;
            return Task.FromResult(model with { FirstRun = false, Status = "Saved and active." });
        });

        Assert.True(retryResult);
        Assert.Equal(2, attempts);
        Assert.Null(state.ErrorMessage);
        Assert.Equal("Saved and active.", state.StatusBannerText);
        Assert.True(state.IsOpen);
    }

    [Fact]
    public async Task ClosingWhileSaveIsInFlightDoesNotReopenOrMutateClosedState()
    {
        var state = new SettingsState();
        state.Open(FirstRunModel(phone: true));

        var tcs = new TaskCompletionSource<SettingsModel>();
        Task<bool> saveTask = state.SaveAsync(_ => tcs.Task);
        Assert.True(state.IsSaving);
        Assert.False(state.CanSave);

        state.Close();
        Assert.False(state.IsOpen);

        tcs.SetResult(ExistingSettingsModel(status: "Late completion"));
        bool result = await saveTask;

        Assert.False(result);
        Assert.False(state.IsOpen);
        Assert.False(state.IsSaving);
    }

    [Fact]
    public async Task FailedRestrictionSurvivesCloseReopenAndRetry()
    {
        var original = SettingsState.DefaultFirstRunModel() with { FirstRun = false, Outlook = true };
        var state = new SettingsState();
        state.Open(original);
        state.SetOutlook(false);
        await state.SaveAsync(_ => throw new IOException("Could not save."));
        state.Close();
        state.Open(original with { AccessDenied = true });
        Assert.False(state.Draft.Outlook);
        Assert.Equal("&Retry", state.SaveButtonText);
        Assert.True(state.ShowPrivacySettings);
        state.SetShowPopup(false);
        Assert.True(state.ShowPrivacySettings);
        Assert.Equal("&Retry", state.SaveButtonText);
        Assert.Contains("Could not save", state.StatusBannerText);
        bool? retried = null;
        Assert.True(await state.SaveAsync(model =>
        {
            retried = model.Outlook;
            return Task.FromResult(model);
        }));
        Assert.False(retried);
    }
}
