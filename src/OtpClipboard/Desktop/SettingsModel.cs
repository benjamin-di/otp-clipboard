namespace OtpClipboard.Desktop;

internal sealed record SettingsModel(
    bool FirstRun,
    bool Phone,
    bool Outlook,
    bool OtherApps,
    bool Bridge,
    bool RequireUnlock,
    bool ShowPopup,
    bool AutoClear,
    bool StartWithWindows,
    bool CanChangeStartup,
    string Status,
    bool AccessDenied);

internal static class SettingsCopy
{
    internal const string SyntheticSampleCode = "482910";
    internal const string SyntheticSampleFormatted = "482 910";

    internal const string SetupWindowTitle = "OTP Clipboard — Setup";
    internal const string SettingsWindowTitle = "OTP Clipboard — Settings";

    internal const string SetupIntro =
        "Choose which sources OTP Clipboard may watch. Nothing starts until you confirm below. " +
        "Windows notification access is system-wide, and OTP Clipboard only reads sources you enable.";

    internal const string SettingsIntro =
        "Manage verification code sources, protection, and clipboard behavior. " +
        "You can turn off all sources here to stop monitoring.";

    internal const string PhoneLabel = "&Phone notifications (Phone Link, Sefirah, KDE Connect)";
    internal const string PhoneNote =
        "Includes Phone Link notifications and accessible feed cards. Messages forwarded from your phone stay in this category.";

    internal const string OutlookLabel = "&Outlook on this PC";
    internal const string OutlookNote =
        "Read Outlook notifications and recent Classic Outlook email bodies. " +
        "Direct local Outlook copies skip Windows Hello.";

    internal const string RequireUnlockLabel = "Require &Windows Hello for phone and advanced sources";
    internal const string RequireUnlockNote =
        "Masks codes until approval. Excludes local Outlook and explicitly preauthorized bridge requests.";

    internal const string ShowPopupLabel = "Show &floating paste card (20 s, pauses on hover)";
    internal const string AutoClearLabel = "Clear &clipboard after 60 seconds (best-effort)";
    internal const string ClipboardScopeNote =
        "Copying a code replaces your current clipboard, auto-clear is best-effort, and other apps can read the clipboard while a code is present.";

    internal const string StartWithWindowsLabel = "Start with Wi&ndows";
    internal const string StartupUnavailableNote =
        "Startup setting is managed by Windows policy or unavailable in this environment.";

    internal const string OtherAppsLabel = "O&ther Windows apps";
    internal const string BridgeLabel = "Local &bridge pipe";
    internal const string AdvancedNote =
        "Other apps covers all remaining Windows notifications. The bridge accepts local requests without notification access.";

    internal const string AdvancedConfirmLabel =
        "I &understand and want to enable these advanced sources";

    internal const string AccessDeniedGuidance =
        "Windows notification access is denied or pending. " +
        "Open Windows settings to allow access, then select Check again. You can still try the sample.";

    internal const string SampleCardHeader =
        "Synthetic sample (not copied to clipboard): " + SyntheticSampleFormatted;

    internal const string SampleFieldPrompt =
        "In-window test box (no clipboard write or external typing):";

    internal const string SampleInsertedNote =
        "Inserted synthetic sample " + SyntheticSampleCode + " into the test box above. Clipboard was not changed.";

    internal const string GenericSaveError =
        "Could not save settings. Please review your selections and try again.";

    internal const string FirstRunNoSourceHint =
        "Select at least one source to continue (or enable Local bridge pipe in Advanced).";

    internal const string StoppedStateHint =
        "No sources selected — saving will keep monitoring stopped.";

    internal const string AdvancedConfirmHint =
        "Confirm the advanced source warning above before saving.";
}

/// <summary>
/// Pure, deterministic state machine for <see cref="SettingsWindow"/>.
/// Owns draft edits, validation, explicit advanced confirmation, synthetic sample state,
/// and async save/retry/error transitions without any Win32 or provider side effects.
/// </summary>
internal sealed class SettingsState
{
    private SettingsModel _baseline;
    private SettingsModel _draft;
    private bool _isOpen;
    private bool _isSaving;
    private bool _advancedConfirmed;
    private bool _sampleVisible;
    private string _sampleFieldText = string.Empty;
    private bool _sampleInserted;
    private string? _errorMessage;
    private int _openGeneration;

    public SettingsState(SettingsModel? initialModel = null)
    {
        _baseline = initialModel ?? DefaultFirstRunModel();
        _draft = _baseline;
    }

    public static SettingsModel DefaultFirstRunModel() => new(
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
        Status: "Review your choices and select Continue to begin.",
        AccessDenied: false);

    public SettingsModel Baseline => _baseline;
    public SettingsModel Draft => _draft;
    public bool IsOpen => _isOpen;
    public bool IsSaving => _isSaving;
    public bool AdvancedConfirmed => _advancedConfirmed;
    public bool SampleVisible => _sampleVisible;
    public string SampleFieldText => _sampleFieldText;
    public bool SampleInserted => _sampleInserted;
    public string? ErrorMessage => _errorMessage;

    public bool HasAnySource => _draft.Phone || _draft.Outlook || _draft.OtherApps || _draft.Bridge;

    /// <summary>
    /// Explicit confirmation is required whenever the user newly enables Other Windows apps
    /// or Local bridge pipe (or on first run when either is enabled).
    /// </summary>
    public bool NeedsAdvancedConfirmation =>
        (_draft.OtherApps && (_baseline.FirstRun || !_baseline.OtherApps)) ||
        (_draft.Bridge && (_baseline.FirstRun || !_baseline.Bridge));

    public bool CanSave
    {
        get
        {
            if (!_isOpen || _isSaving) return false;
            if (_draft.FirstRun && !HasAnySource) return false;
            if (NeedsAdvancedConfirmation && !_advancedConfirmed) return false;
            return true;
        }
    }

    public string WindowTitle =>
        _draft.FirstRun ? SettingsCopy.SetupWindowTitle : SettingsCopy.SettingsWindowTitle;

    public string IntroText =>
        _draft.FirstRun ? SettingsCopy.SetupIntro : SettingsCopy.SettingsIntro;

    public string SaveButtonText
    {
        get
        {
            if (_isSaving) return "Saving...";
            if (!string.IsNullOrEmpty(_errorMessage)) return "&Retry";
            if (_draft.AccessDenied) return "Check &again";
            return _draft.FirstRun ? "&Continue" : "&Save";
        }
    }

    public string StatusBannerText
    {
        get
        {
            if (!string.IsNullOrEmpty(_errorMessage))
                return _errorMessage;
            if (_draft.AccessDenied)
                return string.IsNullOrWhiteSpace(_draft.Status)
                    ? SettingsCopy.AccessDeniedGuidance
                    : $"{_draft.Status} {SettingsCopy.AccessDeniedGuidance}";
            if (!HasAnySource)
                return _draft.FirstRun
                    ? SettingsCopy.FirstRunNoSourceHint
                    : string.IsNullOrWhiteSpace(_draft.Status)
                        ? SettingsCopy.StoppedStateHint
                        : $"{_draft.Status} ({SettingsCopy.StoppedStateHint})";
            if (NeedsAdvancedConfirmation && !_advancedConfirmed)
                return SettingsCopy.AdvancedConfirmHint;
            return _draft.Status;
        }
    }

    /// <summary>
    /// Opens the window with <paramref name="model"/>. If already open, returns false and
    /// preserves all in-progress edits without overwriting them.
    /// </summary>
    public bool Open(SettingsModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_isOpen)
            return false;

        _openGeneration++;
        _baseline = NormalizeModel(model);
        // Keep the restricted draft and its recovery actions until a write succeeds.
        if (_errorMessage is null) _draft = _baseline;
        _isOpen = true;
        _isSaving = false;
        _advancedConfirmed = false;
        _sampleVisible = false;
        _sampleFieldText = string.Empty;
        _sampleInserted = false;
        return true;
    }

    public void Close()
    {
        if (!_isOpen) return;
        _openGeneration++;
        _isOpen = false;
        _isSaving = false;
    }

    public bool ShowPrivacySettings => _draft.AccessDenied || _errorMessage is not null;

    public void UpdateAccess(string status, bool denied)
    {
        _draft = _draft with { Status = status, AccessDenied = denied };
    }

    public void SetPhone(bool value)
    {
        if (_isSaving) return;
        _draft = _draft with { Phone = value };
    }

    public void SetOutlook(bool value)
    {
        if (_isSaving) return;
        _draft = _draft with { Outlook = value };
    }

    public void SetOtherApps(bool value)
    {
        if (_isSaving) return;
        bool wasEnabled = _draft.OtherApps;
        _draft = _draft with { OtherApps = value };
        if (value && !wasEnabled)
            _advancedConfirmed = false;
        if (!NeedsAdvancedConfirmation)
            _advancedConfirmed = false;
    }

    public void SetBridge(bool value)
    {
        if (_isSaving) return;
        bool wasEnabled = _draft.Bridge;
        _draft = _draft with { Bridge = value };
        if (value && !wasEnabled)
            _advancedConfirmed = false;
        if (!NeedsAdvancedConfirmation)
            _advancedConfirmed = false;
    }

    public void SetAdvancedConfirmed(bool value)
    {
        if (_isSaving) return;
        _advancedConfirmed = value && NeedsAdvancedConfirmation;
    }

    public void SetRequireUnlock(bool value)
    {
        if (_isSaving) return;
        _draft = _draft with { RequireUnlock = value };
    }

    public void SetShowPopup(bool value)
    {
        if (_isSaving) return;
        _draft = _draft with { ShowPopup = value };
    }

    public void SetAutoClear(bool value)
    {
        if (_isSaving) return;
        _draft = _draft with { AutoClear = value };
    }

    public void SetStartWithWindows(bool value)
    {
        if (_isSaving || !_draft.CanChangeStartup) return;
        _draft = _draft with { StartWithWindows = value };
    }

    /// <summary>
    /// Opens the in-window synthetic sample panel and populates the in-window test field with
    /// the synthetic code 482910. Never touches clipboard, providers, or external windows.
    /// </summary>
    public void TriggerSample()
    {
        _sampleVisible = true;
        _sampleFieldText = SettingsCopy.SyntheticSampleCode;
        _sampleInserted = true;
    }

    public void SetSampleFieldText(string text)
    {
        _sampleFieldText = text ?? string.Empty;
    }

    public async Task<bool> SaveAsync(Func<SettingsModel, Task<SettingsModel>> saveCallback)
    {
        ArgumentNullException.ThrowIfNull(saveCallback);
        if (!CanSave)
            return false;

        int generation = _openGeneration;
        SettingsModel submission = _draft;
        _isSaving = true;

        try
        {
            SettingsModel refreshed = await saveCallback(submission);
            if (!_isOpen || generation != _openGeneration)
                return false;

            SettingsModel normalized = NormalizeModel(refreshed ?? submission);
            _baseline = normalized;
            _draft = normalized;
            _advancedConfirmed = false;
            _errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            if (!_isOpen || generation != _openGeneration)
                return false;

            _errorMessage = SanitizeErrorMessage(ex.Message);
            return false;
        }
        finally
        {
            if (generation == _openGeneration)
                _isSaving = false;
        }
    }

    internal static string SanitizeErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return SettingsCopy.GenericSaveError;

        string trimmed = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (trimmed.Length == 0)
            return SettingsCopy.GenericSaveError;
        return trimmed.Length > 260 ? trimmed[..260] + "…" : trimmed;
    }

    private static SettingsModel NormalizeModel(SettingsModel model) =>
        model with { Status = model.Status ?? string.Empty };
}
