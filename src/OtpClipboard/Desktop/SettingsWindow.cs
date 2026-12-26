using System.ComponentModel;
using System.Runtime.InteropServices;
using static OtpClipboard.Desktop.NativeMethods;
using static OtpClipboard.Desktop.SettingsLayout;
using static OtpClipboard.Desktop.SettingsNative;

namespace OtpClipboard.Desktop;

/// <summary>
/// Accessible, DPI-aware, modeless native Win32 setup and settings window.
/// Runs on the existing STA UI thread with standard controls, keyboard navigation,
/// high-contrast system colors, vertical scrolling for small screens, and zero
/// clipboard or external-typing side effects.
/// </summary>
internal sealed class SettingsWindow : IDisposable
{
    private const uint WM_APP_SAVE_DONE = 0x8010;

    private const uint WindowStyle =
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_THICKFRAME | WS_CLIPCHILDREN;

    private const uint WindowExStyle = WS_EX_CONTROLPARENT;

    private readonly Func<SettingsModel, Task<SettingsModel>> _save;
    private readonly Action _closed;
    private readonly Action _openPrivacySettings;
    private readonly uint _uiThread;
    private readonly IntPtr _module;
    private readonly string _className = "OtpClipboard.SettingsWindow." + Guid.NewGuid().ToString("N");
    private readonly WindowProc _windowProc;
    private readonly SettingsState _state = new();
    private readonly Dictionary<int, IntPtr> _controls = new();
    private readonly HashSet<int> _headerIds =
    [
        IdSourcesHeader, IdProtectionHeader, IdAdvancedHeader, IdSampleHeader
    ];
    private readonly HashSet<int> _noteIds =
    [
        IdPhoneNote, IdOutlookNote, IdRequireUnlockNote, IdClipboardNote,
        IdStartupNote, IdAdvancedNote, IdSamplePrompt, IdSampleNote
    ];

    private GCHandle _nativeRoot;
    private bool _classRegistered;
    private bool _disposed;
    private bool _syncing;
    private bool _resizingProgrammatically;
    private IntPtr _hwnd;
    private IntPtr _icon;
    private IntPtr _bodyFont;
    private IntPtr _headerFont;
    private uint _dpi = 96;
    private int _scrollOffset;
    private SettingsLayoutResult? _lastLayout;
    private Task _activeSaveTask = Task.CompletedTask;

    public SettingsWindow(
        Func<SettingsModel, Task<SettingsModel>> save,
        Action closed,
        Action openPrivacySettings)
    {
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(closed);
        ArgumentNullException.ThrowIfNull(openPrivacySettings);

        _save = save;
        _closed = closed;
        _openPrivacySettings = openPrivacySettings;
        _uiThread = GetCurrentThreadId();
        _module = GetModuleHandle(null);
        _windowProc = WndProc;
    }

    internal event Action? Activated;

    internal void UpdateAccess(string status, bool denied)
    {
        if (!IsVisible || _state.IsSaving || _state.Draft.FirstRun || _state.ErrorMessage != null) return;
        _state.UpdateAccess(status, denied);
        RefreshUi(relayout: true);
    }

    public bool IsVisible =>
        !_disposed && _state.IsOpen && _hwnd != IntPtr.Zero && IsWindowVisible(_hwnd);

    internal IntPtr Handle => _hwnd;
    internal SettingsState State => _state;
    internal Task ActiveSaveTask => _activeSaveTask;

    public void Show(SettingsModel model)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(model);

        if (IsVisible)
        {
            // Already visible: focus without overwriting user edits.
            if (IsIconic(_hwnd))
                ShowWindow(_hwnd, SW_RESTORE);
            BringWindowToTop(_hwnd);
            SetForegroundWindow(_hwnd);
            return;
        }

        _state.Open(model);
        EnsureWindowCreated();
        _scrollOffset = 0;
        SyncControlsFromState();
        ApplyLayout(resizeWindowToFit: true);

        ShowWindow(_hwnd, SW_SHOW);
        BringWindowToTop(_hwnd);
        SetForegroundWindow(_hwnd);

        if (_controls.TryGetValue(IdPhoneCheck, out IntPtr firstControl) && firstControl != IntPtr.Zero)
            SetFocus(firstControl);
    }

    public bool Preprocess(ref MSG message)
    {
        VerifyAccess();
        if (_disposed || !IsVisible)
            return false;

        return IsDialogMessage(_hwnd, ref message);
    }

    internal string GetControlText(int controlId)
    {
        VerifyAccess();
        return _controls.TryGetValue(controlId, out IntPtr h) && h != IntPtr.Zero
            ? ReadWindowText(h)
            : string.Empty;
    }

    internal bool IsControlEnabled(int controlId)
    {
        VerifyAccess();
        return _controls.TryGetValue(controlId, out IntPtr h) && h != IntPtr.Zero && IsWindowEnabled(h);
    }

    internal bool IsControlVisible(int controlId)
    {
        VerifyAccess();
        return _controls.TryGetValue(controlId, out IntPtr h) && h != IntPtr.Zero && IsWindowVisible(h);
    }

    internal bool IsCheckboxChecked(int controlId)
    {
        VerifyAccess();
        return _controls.TryGetValue(controlId, out IntPtr h) && h != IntPtr.Zero && IsChecked(h);
    }

    internal void ClickControl(int controlId)
    {
        VerifyAccess();
        if (_controls.TryGetValue(controlId, out IntPtr h) && h != IntPtr.Zero)
            SendMessage(h, BM_CLICK, UIntPtr.Zero, IntPtr.Zero);
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != IntPtr.Zero) return;

        _nativeRoot = GCHandle.Alloc(this);
        try
        {
            _icon = LoadImage(
                IntPtr.Zero,
                Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
                1, 32, 32, 0x10);
            if (_icon == IntPtr.Zero)
                _icon = CopyIcon(LoadIcon(IntPtr.Zero, new IntPtr(32512)));

            var cls = new WNDCLASSEX
            {
                Size = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
                Instance = _module,
                ClassName = _className,
                Icon = _icon,
                SmallIcon = _icon,
                Cursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)), // IDC_ARROW
                Background = new IntPtr(COLOR_WINDOW + 1),
            };
            if (RegisterClassEx(ref cls) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            _classRegistered = true;

            IntPtr oldContext = SetThreadDpiAwarenessContext(PerMonitorV2);
            try
            {
                _hwnd = CreateWindowEx(
                    WindowExStyle,
                    _className,
                    _state.WindowTitle,
                    WindowStyle,
                    100, 100, 560, 620,
                    IntPtr.Zero, IntPtr.Zero, _module, IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                if (oldContext != IntPtr.Zero)
                    SetThreadDpiAwarenessContext(oldContext);
            }

            uint detectedDpi = GetDpiForWindow(_hwnd);
            _dpi = detectedDpi >= 72 ? detectedDpi : 96;
            CreateChildControls();
            RebuildFonts();
        }
        catch
        {
            DestroyWindowResources();
            throw;
        }
    }

    private void CreateChildControls()
    {
        AddStatic(IdIntro, _state.IntroText);

        AddStatic(IdSourcesHeader, "Sources");
        AddCheckbox(IdPhoneCheck, SettingsCopy.PhoneLabel, groupStart: true);
        AddStatic(IdPhoneNote, SettingsCopy.PhoneNote);
        AddCheckbox(IdOutlookCheck, SettingsCopy.OutlookLabel);
        AddStatic(IdOutlookNote, SettingsCopy.OutlookNote);

        AddStatic(IdProtectionHeader, "Protection & clipboard");
        AddCheckbox(IdRequireUnlockCheck, SettingsCopy.RequireUnlockLabel, groupStart: true);
        AddStatic(IdRequireUnlockNote, SettingsCopy.RequireUnlockNote);
        AddCheckbox(IdShowPopupCheck, SettingsCopy.ShowPopupLabel);
        AddCheckbox(IdAutoClearCheck, SettingsCopy.AutoClearLabel);
        AddStatic(IdClipboardNote, SettingsCopy.ClipboardScopeNote);
        AddCheckbox(IdStartupCheck, SettingsCopy.StartWithWindowsLabel);
        AddStatic(IdStartupNote, SettingsCopy.StartupUnavailableNote);

        AddStatic(IdAdvancedHeader, "Advanced");
        AddCheckbox(IdOtherAppsCheck, SettingsCopy.OtherAppsLabel, groupStart: true);
        AddCheckbox(IdBridgeCheck, SettingsCopy.BridgeLabel);
        AddStatic(IdAdvancedNote, SettingsCopy.AdvancedNote);
        AddCheckbox(IdAdvancedConfirmCheck, SettingsCopy.AdvancedConfirmLabel);

        AddStatic(IdSampleHeader, "Synthetic sample");
        AddStatic(IdSampleCard, SettingsCopy.SampleCardHeader);
        AddStatic(IdSamplePrompt, SettingsCopy.SampleFieldPrompt);
        AddEdit(IdSampleEdit, string.Empty);
        AddButton(IdSampleInsertButton, "&Insert 482910", isDefault: false);
        AddStatic(IdSampleNote, SettingsCopy.SampleInsertedNote);

        AddStatic(IdStatusLabel, string.Empty);

        AddButton(IdTrySampleButton, "Try a sa&mple", isDefault: false, groupStart: true);
        AddButton(IdOpenPrivacyButton, "Open Windows &settings", isDefault: false);
        AddButton(IdSaveButton, _state.SaveButtonText, isDefault: true);
        AddButton(IdCloseButton, "C&lose", isDefault: false);
    }

    private void AddStatic(int id, string text)
    {
        IntPtr h = CreateWindowEx(
            0, "STATIC", text,
            WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX,
            0, 0, 10, 10, _hwnd, new IntPtr(id), _module, IntPtr.Zero);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        _controls[id] = h;
    }

    private void AddCheckbox(int id, string text, bool groupStart = false)
    {
        uint style = WS_CHILD | WS_VISIBLE | WS_TABSTOP | 0x4000 /* BS_NOTIFY */ | BS_AUTOCHECKBOX | BS_MULTILINE;
        if (groupStart) style |= WS_GROUP;
        IntPtr h = CreateWindowEx(
            0, "BUTTON", text, style,
            0, 0, 10, 10, _hwnd, new IntPtr(id), _module, IntPtr.Zero);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        _controls[id] = h;
    }

    private void AddButton(int id, string text, bool isDefault, bool groupStart = false)
    {
        uint style = WS_CHILD | WS_VISIBLE | WS_TABSTOP | 0x4000 /* BS_NOTIFY */ | (isDefault ? BS_DEFPUSHBUTTON : BS_PUSHBUTTON);
        if (groupStart) style |= WS_GROUP;
        IntPtr h = CreateWindowEx(
            0, "BUTTON", text, style,
            0, 0, 10, 10, _hwnd, new IntPtr(id), _module, IntPtr.Zero);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        _controls[id] = h;
    }

    private void AddEdit(int id, string text)
    {
        IntPtr h = CreateWindowEx(
            WS_EX_CLIENTEDGE, "EDIT", text,
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | ES_LEFT | ES_AUTOHSCROLL,
            0, 0, 10, 10, _hwnd, new IntPtr(id), _module, IntPtr.Zero);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        _controls[id] = h;
    }

    private void RebuildFonts()
    {
        IntPtr oldBody = _bodyFont;
        IntPtr oldHeader = _headerFont;

        int bodyHeight = -Scale(15, _dpi);
        int headerHeight = -Scale(16, _dpi);

        _bodyFont = CreateFont(bodyHeight, 0, 0, 0, FW_NORMAL, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        _headerFont = CreateFont(headerHeight, 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

        foreach (var (id, h) in _controls)
        {
            IntPtr font = _headerIds.Contains(id) ? _headerFont : _bodyFont;
            if (font != IntPtr.Zero)
                SendMessage(h, WM_SETFONT, (UIntPtr)(ulong)font.ToInt64(), new IntPtr(1));
        }

        if (oldBody != IntPtr.Zero) DeleteObject(oldBody);
        if (oldHeader != IntPtr.Zero) DeleteObject(oldHeader);
    }

    private void SyncControlsFromState()
    {
        if (_hwnd == IntPtr.Zero) return;
        _syncing = true;
        try
        {
            SetWindowText(_hwnd, _state.WindowTitle);
            SetControlText(IdIntro, _state.IntroText);

            SetChecked(IdPhoneCheck, _state.Draft.Phone);
            SetChecked(IdOutlookCheck, _state.Draft.Outlook);
            SetChecked(IdRequireUnlockCheck, _state.Draft.RequireUnlock);
            SetChecked(IdShowPopupCheck, _state.Draft.ShowPopup);
            SetChecked(IdAutoClearCheck, _state.Draft.AutoClear);
            SetChecked(IdStartupCheck, _state.Draft.StartWithWindows);
            SetChecked(IdOtherAppsCheck, _state.Draft.OtherApps);
            SetChecked(IdBridgeCheck, _state.Draft.Bridge);
            SetChecked(IdAdvancedConfirmCheck, _state.AdvancedConfirmed);

            bool interactive = !_state.IsSaving;
            SetEnabled(IdPhoneCheck, interactive);
            SetEnabled(IdOutlookCheck, interactive);
            SetEnabled(IdRequireUnlockCheck, interactive);
            SetEnabled(IdShowPopupCheck, interactive);
            SetEnabled(IdAutoClearCheck, interactive);
            SetEnabled(IdStartupCheck, interactive && _state.Draft.CanChangeStartup);
            SetEnabled(IdOtherAppsCheck, interactive);
            SetEnabled(IdBridgeCheck, interactive);
            SetEnabled(IdAdvancedConfirmCheck, interactive && _state.NeedsAdvancedConfirmation);

            SetControlText(IdSampleEdit, _state.SampleFieldText);
            SetControlText(IdStatusLabel, _state.StatusBannerText);
            SetControlText(IdSaveButton, _state.SaveButtonText);

            SetEnabled(IdSaveButton, _state.CanSave);
            SetEnabled(IdOpenPrivacyButton, _state.ShowPrivacySettings);
            SetEnabled(IdTrySampleButton, true);
            SetEnabled(IdCloseButton, interactive);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ApplyLayout(bool resizeWindowToFit)
    {
        if (_hwnd == IntPtr.Zero) return;

        GetWorkArea(out RECT work);
        GetNonClientOverhead(out int ncW, out int ncH);
        int sbW = Math.Max(16, GetSystemMetrics(SM_CXVSCROLL));

        int? overrideClientW = null;
        int? overrideClientH = null;
        if (!resizeWindowToFit && GetClientRect(_hwnd, out RECT client))
        {
            overrideClientW = Math.Max(1, client.Right - client.Left);
            overrideClientH = Math.Max(1, client.Bottom - client.Top);
        }

        var layout = Compute(
            _state,
            _dpi,
            work.Left, work.Top, work.Right, work.Bottom,
            ncW, ncH, sbW,
            overrideClientW,
            overrideClientH,
            _scrollOffset);

        _lastLayout = layout;
        _scrollOffset = layout.ScrollOffset;

        if (resizeWindowToFit)
        {
            _resizingProgrammatically = true;
            try
            {
                SetWindowPos(
                    _hwnd, IntPtr.Zero,
                    layout.WindowX, layout.WindowY,
                    layout.WindowWidth, layout.WindowHeight,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
            finally
            {
                _resizingProgrammatically = false;
            }
        }

        UpdateScrollBar(layout);
        PositionControls(layout);
        InvalidateRect(_hwnd, IntPtr.Zero, true);
    }

    private void UpdateScrollBar(SettingsLayoutResult layout)
    {
        if (!layout.NeedsVerticalScroll)
        {
            ShowScrollBar(_hwnd, SB_VERT, false);
            return;
        }

        ShowScrollBar(_hwnd, SB_VERT, true);
        var info = new SCROLLINFO
        {
            Size = (uint)Marshal.SizeOf<SCROLLINFO>(),
            Mask = SIF_ALL,
            Min = 0,
            Max = Math.Max(0, layout.ContentHeight - 1),
            Page = (uint)Math.Max(1, layout.ClientHeight),
            Pos = layout.ScrollOffset,
        };
        SetScrollInfo(_hwnd, SB_VERT, ref info, true);
    }

    private void PositionControls(SettingsLayoutResult layout)
    {
        foreach (var (id, h) in _controls)
        {
            if (layout.ControlRects.TryGetValue(id, out LayoutRect r))
            {
                MoveWindow(h, r.Left, r.Top, r.Width, r.Height, true);
                ShowWindow(h, SW_SHOW);
            }
            else
            {
                ShowWindow(h, SW_HIDE);
            }
        }
    }

    private void ScrollTo(int newOffset)
    {
        if (_lastLayout is null || !_lastLayout.NeedsVerticalScroll)
            return;

        int clamped = Math.Clamp(newOffset, 0, _lastLayout.MaxScrollOffset);
        if (clamped == _scrollOffset)
            return;

        _scrollOffset = clamped;
        ApplyLayout(resizeWindowToFit: false);
    }

    private void EnsureControlVisible(int controlId)
    {
        if (_lastLayout is null || !_lastLayout.NeedsVerticalScroll)
            return;
        if (!_lastLayout.ControlRects.TryGetValue(controlId, out LayoutRect r))
            return;

        int margin = Scale(12, _dpi);
        if (r.Top < margin)
            ScrollTo(_scrollOffset + r.Top - margin);
        else if (r.Bottom > _lastLayout.ClientHeight - margin)
            ScrollTo(_scrollOffset + (r.Bottom - (_lastLayout.ClientHeight - margin)));
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case 6: // WM_ACTIVATE
                if ((wParam.ToUInt64() & 0xffff) != 0) Activated?.Invoke();
                break;
            case WM_CLOSE:
                CloseWindowCore();
                return IntPtr.Zero;

            case WM_COMMAND:
                HandleCommand(wParam);
                return IntPtr.Zero;

            case WM_SIZE:
                if (!_resizingProgrammatically && _state.IsOpen && _hwnd != IntPtr.Zero && !IsIconic(_hwnd))
                    ApplyLayout(resizeWindowToFit: false);
                return IntPtr.Zero;

            case WM_VSCROLL:
                HandleVScroll(wParam);
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                HandleMouseWheel(wParam);
                return IntPtr.Zero;

            case WM_DPICHANGED:
                HandleDpiChanged(wParam, lParam);
                return IntPtr.Zero;

            case WM_GETMINMAXINFO:
                HandleMinMaxInfo(lParam);
                return IntPtr.Zero;

            case WM_SYSCOLORCHANGE:
            case WM_THEMECHANGED:
            case WM_SETTINGCHANGE:
                if (_hwnd != IntPtr.Zero)
                    InvalidateRect(_hwnd, IntPtr.Zero, true);
                return IntPtr.Zero;

            case WM_CTLCOLORSTATIC:
            case WM_CTLCOLORDLG:
            case WM_CTLCOLORBTN:
                return HandleCtlColor(wParam, lParam);

            case WM_APP_SAVE_DONE:
                if (!_disposed && _state.IsOpen)
                    RefreshUi(relayout: true);
                return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private IntPtr HandleCtlColor(UIntPtr wParam, IntPtr lParam)
    {
        IntPtr dc = (IntPtr)(long)wParam.ToUInt64();
        bool highContrast = HighContrastEnabled();
        bool isNote = false;
        if (!highContrast)
        {
            foreach (int noteId in _noteIds)
            {
                if (_controls.TryGetValue(noteId, out IntPtr h) && h == lParam)
                {
                    isNote = true;
                    break;
                }
            }
        }

        SetBkMode(dc, 2); // OPAQUE so dynamic text updates never ghost
        SetBkColor(dc, GetSysColor(COLOR_WINDOW));
        SetTextColor(dc, GetSysColor(isNote ? COLOR_GRAYTEXT : COLOR_WINDOWTEXT));
        return GetSysColorBrush(COLOR_WINDOW);
    }

    private void HandleCommand(UIntPtr wParam)
    {
        if (_syncing || _disposed) return;

        int id = (int)(wParam.ToUInt64() & 0xFFFF);
        int notify = (int)((wParam.ToUInt64() >> 16) & 0xFFFF);

        if (notify == BN_SETFOCUS || notify == EN_SETFOCUS)
        {
            EnsureControlVisible(id);
            return;
        }

        if (notify == EN_CHANGE && id == IdSampleEdit && _controls.TryGetValue(IdSampleEdit, out IntPtr edit))
        {
            _state.SetSampleFieldText(ReadWindowText(edit));
            return;
        }

        if (notify != BN_CLICKED)
            return;

        switch (id)
        {
            case IdPhoneCheck:
                _state.SetPhone(IsCheckboxChecked(IdPhoneCheck));
                RefreshUi(relayout: false);
                break;

            case IdOutlookCheck:
                _state.SetOutlook(IsCheckboxChecked(IdOutlookCheck));
                RefreshUi(relayout: false);
                break;

            case IdRequireUnlockCheck:
                _state.SetRequireUnlock(IsCheckboxChecked(IdRequireUnlockCheck));
                RefreshUi(relayout: false);
                break;

            case IdShowPopupCheck:
                _state.SetShowPopup(IsCheckboxChecked(IdShowPopupCheck));
                RefreshUi(relayout: false);
                break;

            case IdAutoClearCheck:
                _state.SetAutoClear(IsCheckboxChecked(IdAutoClearCheck));
                RefreshUi(relayout: false);
                break;

            case IdStartupCheck:
                _state.SetStartWithWindows(IsCheckboxChecked(IdStartupCheck));
                RefreshUi(relayout: false);
                break;

            case IdOtherAppsCheck:
                _state.SetOtherApps(IsCheckboxChecked(IdOtherAppsCheck));
                RefreshUi(relayout: true);
                break;

            case IdBridgeCheck:
                _state.SetBridge(IsCheckboxChecked(IdBridgeCheck));
                RefreshUi(relayout: true);
                break;

            case IdAdvancedConfirmCheck:
                _state.SetAdvancedConfirmed(IsCheckboxChecked(IdAdvancedConfirmCheck));
                RefreshUi(relayout: false);
                break;

            case IdTrySampleButton:
            case IdSampleInsertButton:
                _state.TriggerSample();
                RefreshUi(relayout: true);
                if (_controls.TryGetValue(IdSampleEdit, out IntPtr sampleEdit))
                {
                    SetFocus(sampleEdit);
                    SendMessage(sampleEdit, EM_SETSEL, UIntPtr.Zero, new IntPtr(-1));
                    EnsureControlVisible(IdSampleEdit);
                }
                break;

            case IdOpenPrivacyButton:
                if (_state.ShowPrivacySettings)
                {
                    try { _openPrivacySettings(); }
                    catch (Exception ex) { BackgroundWork.Report("Open privacy settings", ex); }
                }
                break;

            case IdSaveButton:
            case IDOK:
                if (_state.CanSave)
                    _activeSaveTask = SaveCoreAsync();
                break;

            case IdCloseButton:
            case IDCANCEL:
                CloseWindowCore();
                break;
        }
    }

    private async Task SaveCoreAsync()
    {
        if (_disposed || !_state.CanSave) return;

        Task<bool> saveTask = _state.SaveAsync(_save);
        RefreshUi(relayout: false);

        await saveTask;
        if (_disposed || !_state.IsOpen)
            return;

        if (GetCurrentThreadId() == _uiThread)
        {
            RefreshUi(relayout: true);
            EnsureControlVisible(IdSaveButton);
        }
        else if (_hwnd != IntPtr.Zero)
            PostMessage(_hwnd, WM_APP_SAVE_DONE, UIntPtr.Zero, IntPtr.Zero);
    }

    private void RefreshUi(bool relayout)
    {
        SyncControlsFromState();
        if (relayout)
            ApplyLayout(resizeWindowToFit: false);
    }

    private void CloseWindowCore()
    {
        if (!_state.IsOpen || _state.IsSaving) return;
        _state.Close();
        if (_hwnd != IntPtr.Zero)
            ShowWindow(_hwnd, SW_HIDE);
        try { _closed(); }
        catch (Exception ex) { BackgroundWork.Report("SettingsWindow closed callback", ex); }
    }

    private void HandleVScroll(UIntPtr wParam)
    {
        if (_lastLayout is null || !_lastLayout.NeedsVerticalScroll)
            return;

        int code = (int)(wParam.ToUInt64() & 0xFFFF);
        int line = Scale(28, _dpi);
        int page = Math.Max(line, _lastLayout.ClientHeight - line);

        int target = code switch
        {
            SB_LINEUP => _scrollOffset - line,
            SB_LINEDOWN => _scrollOffset + line,
            SB_PAGEUP => _scrollOffset - page,
            SB_PAGEDOWN => _scrollOffset + page,
            SB_TOP => 0,
            SB_BOTTOM => _lastLayout.MaxScrollOffset,
            SB_THUMBTRACK or SB_THUMBPOSITION => GetScrollTrackPos(),
            _ => _scrollOffset,
        };
        ScrollTo(target);
    }

    private int GetScrollTrackPos()
    {
        var info = new SCROLLINFO
        {
            Size = (uint)Marshal.SizeOf<SCROLLINFO>(),
            Mask = SIF_TRACKPOS,
        };
        return GetScrollInfo(_hwnd, SB_VERT, ref info) ? info.TrackPos : _scrollOffset;
    }

    private void HandleMouseWheel(UIntPtr wParam)
    {
        if (_lastLayout is null || !_lastLayout.NeedsVerticalScroll)
            return;

        short delta = unchecked((short)((wParam.ToUInt64() >> 16) & 0xFFFF));
        int step = Scale(40, _dpi);
        int notches = delta / 120;
        if (notches == 0) notches = delta > 0 ? 1 : -1;
        ScrollTo(_scrollOffset - notches * step);
    }

    private void HandleDpiChanged(UIntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToUInt64() & 0xFFFF);
        if (newDpi >= 72 && newDpi != _dpi)
        {
            _dpi = newDpi;
            RebuildFonts();
        }

        if (lParam != IntPtr.Zero)
        {
            var suggested = Marshal.PtrToStructure<RECT>(lParam);
            _resizingProgrammatically = true;
            try
            {
                SetWindowPos(
                    _hwnd, IntPtr.Zero,
                    suggested.Left, suggested.Top,
                    suggested.Right - suggested.Left, suggested.Bottom - suggested.Top,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
            finally
            {
                _resizingProgrammatically = false;
            }
        }

        ApplyLayout(resizeWindowToFit: false);
    }

    private void HandleMinMaxInfo(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return;
        GetNonClientOverhead(out int ncW, out int ncH);
        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        info.MinTrackSize = new POINT(
            Scale(MinClientWidthDip, _dpi) + ncW,
            Scale(MinClientHeightDip, _dpi) + ncH);
        Marshal.StructureToPtr(info, lParam, false);
    }

    private void GetWorkArea(out RECT work)
    {
        IntPtr monitor = _hwnd != IntPtr.Zero
            ? MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST)
            : MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { Size = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            work = info.Work;
            return;
        }
        work = new RECT { Left = 0, Top = 0, Right = 1280, Bottom = 800 };
    }

    private void GetNonClientOverhead(out int width, out int height)
    {
        var rect = new RECT { Left = 0, Top = 0, Right = 400, Bottom = 400 };
        if (AdjustWindowRectExForDpi(ref rect, WindowStyle, false, WindowExStyle, _dpi))
        {
            width = (rect.Right - rect.Left) - 400;
            height = (rect.Bottom - rect.Top) - 400;
            return;
        }
        width = Scale(16, _dpi);
        height = Scale(39, _dpi);
    }

    private void SetControlText(int id, string text)
    {
        if (_controls.TryGetValue(id, out IntPtr h) && h != IntPtr.Zero)
            SetWindowText(h, text);
    }

    private void SetEnabled(int id, bool enabled)
    {
        if (_controls.TryGetValue(id, out IntPtr h) && h != IntPtr.Zero)
            EnableWindow(h, enabled);
    }

    private void SetChecked(int id, bool isChecked)
    {
        if (_controls.TryGetValue(id, out IntPtr h) && h != IntPtr.Zero)
            SendMessage(h, BM_SETCHECK, new UIntPtr(isChecked ? (uint)BST_CHECKED : (uint)BST_UNCHECKED), IntPtr.Zero);
    }

    private static bool IsChecked(IntPtr hwnd) =>
        SendMessage(hwnd, BM_GETCHECK, UIntPtr.Zero, IntPtr.Zero).ToInt64() == BST_CHECKED;

    private void VerifyAccess()
    {
        if (GetCurrentThreadId() != _uiThread)
            throw new InvalidOperationException("SettingsWindow must be accessed on its UI thread.");
    }

    private void DestroyWindowResources()
    {
        _controls.Clear();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_bodyFont != IntPtr.Zero)
        {
            DeleteObject(_bodyFont);
            _bodyFont = IntPtr.Zero;
        }
        if (_headerFont != IntPtr.Zero)
        {
            DeleteObject(_headerFont);
            _headerFont = IntPtr.Zero;
        }
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
        if (_classRegistered)
        {
            UnregisterClass(_className, _module);
            _classRegistered = false;
        }
        if (_nativeRoot.IsAllocated)
            _nativeRoot.Free();
    }

    public void Dispose()
    {
        VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _state.Close();
        DestroyWindowResources();
    }
}
