using System.ComponentModel;
using System.Runtime.InteropServices;
using OtpClipboard.Core;
using static OtpClipboard.Desktop.NativeMethods;

namespace OtpClipboard.Desktop;

internal sealed record TrayMenuState(
    string StatusHeader,
    string? RecopyMaskedCode,
    bool NeedsNotificationAccess,
    bool PhoneLinkOnly,
    bool WatchLocalOutlook,
    bool AllowLocalBridgePipe,
    bool ShowPopup,
    bool AutoClearClipboard,
    bool RequireUnlock,
    bool? StartWithWindows,
    bool CanChangeStartup,
    bool IsPaused);

internal sealed record TrayMenuActions(
    Func<TrayMenuState> GetState,
    Action RecopyLast,
    Action GrantNotificationAccess,
    Action ScanNow,
    Action TogglePhoneLinkOnly,
    Action ToggleWatchLocalOutlook,
    Action ToggleAllowLocalBridgePipe,
    Action ToggleShowPopup,
    Action ToggleAutoClearClipboard,
    Action ToggleRequireUnlock,
    Action ToggleStartWithWindows,
    Action TogglePause,
    Action Exit);

/// <summary>
/// Pure Win32 system tray icon, English context menu, and floating verification code card.
/// Must be created, invoked, and disposed on the STA UI thread.
/// Adapted from wzp100/OtpClipboard (MIT).
/// </summary>
internal sealed class DesktopIntegration : IDisposable
{
    private const uint FrameMs = 32;
    private const uint CmdPreview = 110;
    private const uint CmdRecopy = 101;
    private const uint CmdGrantAccess = 102;
    private const uint CmdScanNow = 103;
    private const uint CmdPhoneLinkOnly = 104;
    private const uint CmdShowPopup = 105;
    private const uint CmdAutoClear = 106;
    private const uint CmdStartup = 107;
    private const uint CmdPauseResume = 108;
    private const uint CmdExit = 109;
    private const uint CmdAllowLocalBridgePipe = 111;
    private const uint CmdRequireUnlock = 112;
    private const uint CmdWatchLocalOutlook = 113;

    private readonly TrayMenuActions _actions;
    private readonly uint _uiThread;
    private readonly IntPtr _module;
    private readonly string _className = "OtpClipboard.Desktop." + Guid.NewGuid().ToString("N");
    private readonly WindowProc _windowProc;

    private GCHandle _nativeRoot;
    private IntPtr _host, _popup, _icon;
    private uint _taskbarCreated;
    private bool _classRegistered, _trayV4, _wtsRegistered, _disposed, _placing, _menuOpen;
    private bool _visible, _pressed, _hover, _closeHover, _pressedClose, _roundedByDwm;
    private bool _locked, _verifying;
    private long _cardGeneration;
    private Func<IntPtr, string, string, Task<bool>>? _onUnlock;
    private string _code = string.Empty, _display = string.Empty, _source = string.Empty, _rawSource = string.Empty;
    private bool _lightTheme, _highContrast;
    private uint _accentColor, _dpi = 96;
    private IntPtr _monitor;
    private (IntPtr Window, IntPtr Focus) _pressedTarget;
    private UIntPtr _timer;
    private PopupCountdown _countdown = new(TimeProvider.System);
    private PopupFonts? _fonts;

    public event Action<bool>? SessionLockChanged;
    public bool IsTrayAvailable { get; private set; }
    internal bool IsPopupVisible => _visible && _popup != IntPtr.Zero && IsWindowVisible(_popup);
    internal bool IsPopupLocked => _visible && _locked;

    public DesktopIntegration(IntPtr owner, TrayMenuActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        _uiThread = GetCurrentThreadId();
        if (!IsWindow(owner) || GetWindowThreadProcessId(owner, out uint process) != _uiThread ||
            process != (uint)Environment.ProcessId)
        {
            throw new ArgumentException("Owner must be a valid window on the current UI thread.", nameof(owner));
        }

        _actions = actions;
        _module = GetModuleHandle(null);
        _windowProc = WndProc;
        _nativeRoot = GCHandle.Alloc(this);

        try
        {
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            if (_taskbarCreated == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

            var cls = new WNDCLASSEX
            {
                Size = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_windowProc),
                Instance = _module,
                ClassName = _className,
                Style = CS_DROPSHADOW,
                Cursor = LoadCursor(IntPtr.Zero, new IntPtr(32649)), // IDC_HAND
            };
            if (RegisterClassEx(ref cls) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _classRegistered = true;

            IntPtr oldContext = SetThreadDpiAwarenessContext(PerMonitorV2);
            try
            {
                _host = CreateWindowEx(
                    WS_EX_TOOLWINDOW, _className, "OTP Clipboard Tray Host",
                    WS_POPUP, 0, 0, 0, 0,
                    IntPtr.Zero, IntPtr.Zero, _module, IntPtr.Zero);
                if (_host == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                _popup = CreateWindowEx(
                    WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                    _className, "OTP Clipboard Paste Pill",
                    WS_POPUP, 0, 0, 1, 1,
                    _host, IntPtr.Zero, _module, IntPtr.Zero);
                if (_popup == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                int corner = 2; // DWMWCP_ROUND
                _roundedByDwm = DwmSetWindowAttribute(_popup, 33, ref corner, sizeof(int)) == 0;
            }
            finally
            {
                if (oldContext != IntPtr.Zero) SetThreadDpiAwarenessContext(oldContext);
            }

            ChangeWindowMessageFilterEx(_host, _taskbarCreated, 1, IntPtr.Zero);
            _wtsRegistered = WTSRegisterSessionNotification(_host, NOTIFY_FOR_THIS_SESSION);
            _icon = LoadImage(
                IntPtr.Zero,
                Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
                1, 32, 32, 0x10);
            if (_icon == IntPtr.Zero) _icon = CopyIcon(LoadIcon(IntPtr.Zero, new IntPtr(32512)));

            AddTrayIcon();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void UpdateTrayTooltip(string status)
    {
        VerifyAccess();
        if (_disposed || !IsTrayAvailable) return;
        string tip = string.IsNullOrWhiteSpace(status)
            ? "OTP Clipboard"
            : $"OTP Clipboard — {status}";
        if (tip.Length > 120) tip = tip[..120];
        var data = TrayData(tip);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    public (bool Shown, string? FailureReason) ShowCode(string code, string source, IntPtr monitor = default)
    {
        return ShowCardCore(code, source, source, locked: false, onUnlock: null, monitor: monitor);
    }

    public (bool Shown, string? FailureReason) ShowLockedCode(
        string code,
        string source,
        Func<IntPtr, string, string, Task<bool>> onUnlock,
        IntPtr monitor = default)
    {
        ArgumentNullException.ThrowIfNull(onUnlock);
        return ShowCardCore(code, $"{source} · Locked", source, locked: true, onUnlock: onUnlock, monitor: monitor);
    }

    private (bool Shown, string? FailureReason) ShowCardCore(
        string code,
        string displaySource,
        string rawSource,
        bool locked,
        Func<IntPtr, string, string, Task<bool>>? onUnlock,
        IntPtr monitor)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (code.Length is < 4 or > 8 || !code.All(char.IsAsciiDigit))
            throw new ArgumentException("Expected 4–8 digits.", nameof(code));

        DismissCore();
        _cardGeneration++;
        _code = code;
        _source = displaySource;
        _rawSource = rawSource;
        _locked = locked;
        _verifying = false;
        _onUnlock = onUnlock;
        _display = locked ? PopupCountdown.FormatMasked(code.Length) : PopupCountdown.FormatDigits(code);
        _countdown = new(TimeProvider.System);
        _monitor = monitor != IntPtr.Zero ? monitor : ResolveActiveMonitor();
        RefreshTheme();
        _visible = true;
        if (!PlacePopup(out string? placeError))
        {
            DismissCore();
            return (false, placeError ?? "PlacePopup failed");
        }

        _timer = SetTimer(_popup, new UIntPtr(1), FrameMs, IntPtr.Zero);
        if (_timer == UIntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            DismissCore();
            return (false, $"SetTimer failed (0x{err:X})");
        }

        RefreshHover();
        return (true, null);
    }

    internal async Task TriggerUnlockAsync()
    {
        VerifyAccess();
        if (_disposed || !_visible || !_locked || _verifying || _onUnlock is null) return;

        _verifying = true;
        _countdown.SetPaused(true);
        long generation = _cardGeneration;
        string code = _code;
        string rawSource = _rawSource;
        Func<IntPtr, string, string, Task<bool>> callback = _onUnlock;
        InvalidateRect(_popup, IntPtr.Zero, false);

        SetForegroundWindow(_popup);
        bool unlocked;
        try
        {
            unlocked = await callback(_popup, code, rawSource);
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Unlock verification code", ex);
            unlocked = false;
        }

        if (_disposed || !_visible || generation != _cardGeneration)
            return;

        if (!unlocked)
        {
            DismissCore();
            return;
        }

        _locked = false;
        _verifying = false;
        _onUnlock = null;
        _display = PopupCountdown.FormatDigits(code);
        _source = $"{rawSource} · Copied";
        _countdown = new(TimeProvider.System);
        InvalidateRect(_popup, IntPtr.Zero, false);
        RefreshHover();
    }

    private static IntPtr ResolveActiveMonitor()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && IsWindow(fg) && IsWindowVisible(fg) && !IsIconic(fg))
        {
            IntPtr fgMonitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            if (fgMonitor != IntPtr.Zero) return fgMonitor;
        }

        if (GetCursorPos(out var cursor))
        {
            IntPtr cursorMonitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
            if (cursorMonitor != IntPtr.Zero) return cursorMonitor;
        }

        return MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY);
    }

    private void RefreshTheme()
    {
        _highContrast = HighContrastEnabled();
        _lightTheme = UsesLightTheme();
        _accentColor = GetAccentColor(_lightTheme);
    }

    private int Scale(int dip) => (int)Math.Round(dip * _dpi / 96.0);

    private sealed class PopupFonts : IDisposable
    {
        public readonly IntPtr Icon, Code, Hint;

        public PopupFonts(DesktopIntegration owner)
        {
            Icon = owner.CreatePopupFont(15, 400, "Segoe MDL2 Assets");
            Code = owner.CreatePopupFont(28, 600, "Consolas");
            Hint = owner.CreatePopupFont(13, 500, "Segoe UI");
        }

        public void Dispose()
        {
            foreach (IntPtr font in new[] { Icon, Code, Hint })
                if (font != IntPtr.Zero) DeleteObject(font);
        }
    }

    private IntPtr CreatePopupFont(int dip, int weight, string face) =>
        CreateFont(-Scale(dip), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, face);

    private static bool UsesLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int value || value != 0;
        }
        catch { return true; }
    }

    private static uint GetAccentColor(bool light)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] palette && palette.Length >= 32)
            {
                int i = (light ? 4 : 1) * 4;
                return ColorRgb(palette[i], palette[i + 1], palette[i + 2]);
            }
        }
        catch { }
        return light ? ColorRgb(0, 95, 184) : ColorRgb(96, 205, 255);
    }

    private static uint ColorRgb(byte red, byte green, byte blue) =>
        red | (uint)(green << 8) | (uint)(blue << 16);

    private bool PlacePopup(out string? failureReason)
    {
        failureReason = null;
        if (_placing) return true;
        _placing = true;
        var previous = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            var monitor = new MONITORINFO { Size = (uint)Marshal.SizeOf<MONITORINFO>() };
            bool monitorRemoved = !GetMonitorInfo(_monitor, ref monitor);
            if (monitorRemoved)
            {
                _monitor = ResolveActiveMonitor();
                if (!GetMonitorInfo(_monitor, ref monitor))
                {
                    failureReason = "GetMonitorInfo failed";
                    return false;
                }
            }

            var work = monitor.Work;
            // Query DPI only after the window is on its destination monitor.
            // Always pass SWP_NOOWNERZORDER so the hidden non-topmost _host owner never pulls _popup out of topmost.
            if ((monitorRemoved || !IsWindowVisible(_popup)) && !SetWindowPos(_popup, HwndTopmost,
                    work.Left, work.Top, 1, 1, SWP_NOACTIVATE | SWP_NOOWNERZORDER))
            {
                failureReason = $"SetWindowPos(probe) failed (0x{Marshal.GetLastWin32Error():X})";
                return false;
            }
            _dpi = Math.Max(96u, GetDpiForWindow(_popup));
            _fonts?.Dispose();
            _fonts = new PopupFonts(this);
            int margin = Scale(16);
            int width = Math.Min(Scale(300), work.Right - work.Left - 2 * margin);
            int height = Math.Min(Scale(104), work.Bottom - work.Top - 2 * margin);
            if (width <= 0 || height <= 0)
            {
                failureReason = $"Invalid popup bounds ({width}x{height})";
                return false;
            }
            if (!SetWindowPos(_popup, HwndTopmost, work.Right - margin - width,
                    work.Bottom - margin - height, width, height,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER))
            {
                failureReason = $"SetWindowPos(show) failed (0x{Marshal.GetLastWin32Error():X})";
                return false;
            }
            ShowWindow(_popup, SW_SHOWNOACTIVATE);
            InvalidateRect(_popup, IntPtr.Zero, false);
            UpdateWindow(_popup);
            return true;
        }
        finally
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
            _placing = false;
        }
    }

    private RECT CloseRect(int width) => new()
    {
        Left = width - Scale(40), Right = width - Scale(6), Top = Scale(4), Bottom = Scale(36),
    };

    private static bool Contains(RECT rect, int x, int y) =>
        x >= rect.Left && y >= rect.Top && x < rect.Right && y < rect.Bottom;

    private void RefreshHover()
    {
        // A leave queued for a previous card can arrive after its replacement is shown.
        if (_visible && GetCursorPos(out var p) && WindowFromPoint(p) == _popup && ScreenToClient(_popup, ref p))
            UpdateHover(p.X, p.Y, renewTracking: true);
        else
            UpdateHover(-1, -1);
    }

    private void UpdateHover(int x, int y, bool renewTracking = false)
    {
        if (!GetClientRect(_popup, out var client)) return;
        bool inside = Contains(client, x, y);
        bool close = inside && Contains(CloseRect(client.Right), x, y);
        if (inside && (!_hover || renewTracking))
        {
            var track = new TRACKMOUSEEVENT
            {
                Size = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), Flags = TME_LEAVE, Window = _popup,
            };
            inside = TrackMouseEvent(ref track);
        }
        if (_hover == inside && _closeHover == close) return;
        _hover = inside;
        _closeHover = close;
        _countdown.SetPaused(inside);
        InvalidateRect(_popup, IntPtr.Zero, false);
    }

    private void FillCode()
    {
        if (!_visible || _countdown.Remaining == TimeSpan.Zero || ModifiersDown()) return;
        if (_pressedTarget == default || _pressedTarget != CurrentTarget()) return;

        var inputs = new INPUT[_code.Length * 2];
        for (int i = 0; i < _code.Length; i++)
        {
            inputs[i * 2] = UnicodeInput(_code[i], keyUp: false);
            inputs[i * 2 + 1] = UnicodeInput(_code[i], keyUp: true);
        }
        if (_pressedTarget == CurrentTarget() && !ModifiersDown() &&
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) > 0)
            DismissCore();
    }

    private static (IntPtr Window, IntPtr Focus) CurrentTarget()
    {
        IntPtr target = GetForegroundWindow();
        uint thread = GetWindowThreadProcessId(target, out uint pid);
        var info = new GUITHREADINFO { Size = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (thread == 0 || pid == Environment.ProcessId || !GetGUIThreadInfo(thread, ref info) ||
            info.Focus == IntPtr.Zero || (info.Flags & 0x1E) != 0) return default;
        return (target, info.Focus);
    }

    private static INPUT UnicodeInput(char c, bool keyUp) => new()
    {
        Type = 1,
        Data = new INPUTUNION { Keyboard = new KEYBDINPUT { Scan = c, Flags = keyUp ? 6u : 4u } },
    };

    private static bool ModifiersDown() =>
        (GetAsyncKeyState(0x10) & 0x8000) != 0 || (GetAsyncKeyState(0x11) & 0x8000) != 0 ||
        (GetAsyncKeyState(0x12) & 0x8000) != 0 || (GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
        (GetAsyncKeyState(0x5C) & 0x8000) != 0;

    private NOTIFYICONDATA TrayData(string tip = "OTP Clipboard") => new()
    {
        Size = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        Window = _host,
        Id = 1,
        Flags = 1 | 2 | 4 | 0x80,
        Callback = WM_APP_TRAY,
        Icon = _icon,
        Tip = tip,
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private void AddTrayIcon()
    {
        var data = TrayData();
        IsTrayAvailable = _icon != IntPtr.Zero &&
            (Shell_NotifyIcon(NIM_ADD, ref data) || Shell_NotifyIcon(NIM_MODIFY, ref data));
        data.Version = 4;
        _trayV4 = IsTrayAvailable && Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    private void ShowTrayMenu(UIntPtr position)
    {
        if (_menuOpen) return;

        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        uint command = 0;
        IntPtr menuMonitor = IntPtr.Zero;
        try
        {
            TrayMenuState state = _actions.GetState();

            AppendMenu(menu, MF_STRING | MF_DISABLED | MF_GRAYED, UIntPtr.Zero, state.StatusHeader);
            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

            if (!string.IsNullOrEmpty(state.RecopyMaskedCode))
            {
                AppendMenu(menu, MF_STRING, new UIntPtr(CmdRecopy), $"Recopy {state.RecopyMaskedCode}");
            }

            if (state.NeedsNotificationAccess)
            {
                AppendMenu(menu, MF_STRING, new UIntPtr(CmdGrantAccess), "Grant Notification Access...");
            }

            AppendMenu(menu, MF_STRING, new UIntPtr(CmdScanNow), "Scan Current Notifications");
            AppendMenu(menu, MF_STRING, new UIntPtr(CmdPreview), "Test Popup Preview");
            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

            AppendMenu(menu, MF_STRING | (state.PhoneLinkOnly ? MF_CHECKED : 0),
                new UIntPtr(CmdPhoneLinkOnly), "Phone Bridges Only");
            AppendMenu(menu, MF_STRING | (state.WatchLocalOutlook ? MF_CHECKED : 0),
                new UIntPtr(CmdWatchLocalOutlook), "Local Outlook (Direct Copy)");
            AppendMenu(menu, MF_STRING | (state.AllowLocalBridgePipe ? MF_CHECKED : 0),
                new UIntPtr(CmdAllowLocalBridgePipe), "Allow Local Bridge Pipe");
            AppendMenu(menu, MF_STRING | (state.ShowPopup ? MF_CHECKED : 0),
                new UIntPtr(CmdShowPopup), "Floating Paste Card");
            AppendMenu(menu, MF_STRING | (state.AutoClearClipboard ? MF_CHECKED : 0),
                new UIntPtr(CmdAutoClear), "Auto-Clear Clipboard (60s)");
            AppendMenu(menu, MF_STRING | (state.RequireUnlock ? MF_CHECKED : 0),
                new UIntPtr(CmdRequireUnlock), "Require Unlock (Windows Hello)");

            uint startupFlags = MF_STRING |
                (state.StartWithWindows == true ? MF_CHECKED : 0) |
                (state.CanChangeStartup ? 0 : MF_DISABLED | MF_GRAYED);
            AppendMenu(menu, startupFlags, new UIntPtr(CmdStartup), "Start with Windows");

            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenu(menu, MF_STRING, new UIntPtr(CmdPauseResume), state.IsPaused ? "Resume" : "Pause");
            AppendMenu(menu, MF_STRING, new UIntPtr(CmdExit), "Exit");

            POINT point;
            if (_trayV4)
                point = new POINT(unchecked((short)position.ToUInt64()), unchecked((short)(position.ToUInt64() >> 16)));
            else if (!GetCursorPos(out point))
                return;
            if (point.X == -1 && point.Y == -1 && !GetCursorPos(out point)) return;

            menuMonitor = MonitorFromPoint(point, 2);
            if (!SetForegroundWindow(_host)) return;
            _menuOpen = true;
            command = TrackPopupMenu(menu, 0x100 | 0x2, point.X, point.Y, 0, _host, IntPtr.Zero);
        }
        finally
        {
            _menuOpen = false;
            DestroyMenu(menu);
            if (!_disposed)
            {
                PostMessage(_host, WM_NULL, UIntPtr.Zero, IntPtr.Zero);
                var data = TrayData();
                Shell_NotifyIcon(NIM_SETFOCUS, ref data);
            }
        }

        if (_disposed) return;
        switch (command)
        {
            case CmdPreview: ShowCode("482910", "OTP Clipboard · Preview", menuMonitor); break;
            case CmdRecopy: _actions.RecopyLast(); break;
            case CmdGrantAccess: _actions.GrantNotificationAccess(); break;
            case CmdScanNow: _actions.ScanNow(); break;
            case CmdPhoneLinkOnly: _actions.TogglePhoneLinkOnly(); break;
            case CmdWatchLocalOutlook: _actions.ToggleWatchLocalOutlook(); break;
            case CmdAllowLocalBridgePipe: _actions.ToggleAllowLocalBridgePipe(); break;
            case CmdShowPopup: _actions.ToggleShowPopup(); break;
            case CmdAutoClear: _actions.ToggleAutoClearClipboard(); break;
            case CmdRequireUnlock: _actions.ToggleRequireUnlock(); break;
            case CmdStartup: _actions.ToggleStartWithWindows(); break;
            case CmdPauseResume: _actions.TogglePause(); break;
            case CmdExit: _actions.Exit(); break;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, UIntPtr wp, IntPtr lp)
    {
        try
        {
            if (!_disposed && hwnd == _host)
            {
                if (message == _taskbarCreated)
                {
                    IsTrayAvailable = false;
                    AddTrayIcon();
                    return IntPtr.Zero;
                }
                if (message == WM_WTSSESSION_CHANGE)
                {
                    uint change = unchecked((uint)wp.ToUInt64());
                    if (change == WTS_SESSION_LOCK)
                    {
                        DismissCore();
                        SessionLockChanged?.Invoke(true);
                    }
                    else if (change == WTS_SESSION_UNLOCK)
                    {
                        SessionLockChanged?.Invoke(false);
                    }
                    return IntPtr.Zero;
                }
                if (message == WM_APP_TRAY)
                {
                    uint notification = _trayV4 ? (uint)(lp.ToInt64() & 0xFFFF) : unchecked((uint)lp.ToInt64());
                    if (notification is WM_CONTEXTMENU or NIN_SELECT or NIN_KEYSELECT ||
                        (!_trayV4 && notification is WM_RBUTTONUP or WM_LBUTTONUP))
                    {
                        ShowTrayMenu(wp);
                    }
                    return IntPtr.Zero;
                }
            }

            if (!_disposed && hwnd == _popup)
            {
                switch (message)
                {
                    case WM_MOUSEACTIVATE: return new IntPtr(3); // MA_NOACTIVATE
                    case WM_ERASEBKGND: return new IntPtr(1);
                    case WM_PAINT:
                        if (_visible) PaintPopup(); else ConsumeInvalidatedRegion(hwnd);
                        return IntPtr.Zero;
                    case WM_MOUSEMOVE:
                        if (_visible) UpdateHover(unchecked((short)lp.ToInt64()), unchecked((short)(lp.ToInt64() >> 16)));
                        return IntPtr.Zero;
                    case WM_MOUSELEAVE:
                        RefreshHover();
                        return IntPtr.Zero;
                    case WM_LBUTTONDOWN:
                        if (_visible)
                        {
                            GetClientRect(_popup, out var bounds);
                            _pressedClose = Contains(CloseRect(bounds.Right), unchecked((short)lp.ToInt64()), unchecked((short)(lp.ToInt64() >> 16)));
                            _pressedTarget = _pressedClose || ModifiersDown() ? default : CurrentTarget();
                            _pressed = true;
                            SetCapture(_popup);
                            InvalidateRect(_popup, IntPtr.Zero, false);
                        }
                        return IntPtr.Zero;
                    case WM_LBUTTONUP:
                        bool pressed = _pressed;
                        _pressed = false;
                        if (GetCapture() == _popup) ReleaseCapture();
                        GetClientRect(_popup, out RECT client);
                        int x = unchecked((short)lp.ToInt64()), y = unchecked((short)(lp.ToInt64() >> 16));
                        if (pressed && Contains(client, x, y) && _pressedClose == Contains(CloseRect(client.Right), x, y))
                        {
                            if (_pressedClose) DismissCore();
                            else if (_locked) BackgroundWork.Run("Unlock verification code", TriggerUnlockAsync);
                            else FillCode();
                        }
                        return IntPtr.Zero;
                    case WM_CAPTURECHANGED:
                        _pressed = false;
                        InvalidateRect(_popup, IntPtr.Zero, false);
                        return IntPtr.Zero;
                    case WM_RBUTTONUP:
                    case WM_CLOSE:
                        DismissCore();
                        return IntPtr.Zero;
                    case WM_TIMER:
                        if (_visible && wp == _timer && !_countdown.Paused)
                        {
                            if (_countdown.Remaining == TimeSpan.Zero) DismissCore();
                            else if (GetClientRect(hwnd, out var bar))
                            {
                                bar.Top = bar.Bottom - Scale(3);
                                InvalidateRect(hwnd, ref bar, false);
                            }
                        }
                        return IntPtr.Zero;
                    case WM_SETTINGCHANGE:
                    case WM_THEMECHANGED:
                    case WM_SYSCOLORCHANGE:
                        if (_visible) RefreshTheme();
                        goto case WM_DISPLAYCHANGE;
                    case WM_DPICHANGED:
                    case WM_DISPLAYCHANGE:
                        if (_visible && !_placing && !PlacePopup(out _)) DismissCore();
                        return IntPtr.Zero;
                }
            }
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Tray or popup callback", ex);
            DismissCore();
        }
        return DefWindowProc(hwnd, message, wp, lp);
    }

    private readonly record struct PopupColors(uint Background, uint Hover, uint Pressed, uint Text,
        uint Secondary, uint Divider, uint Border, uint Accent);

    private PopupColors Palette()
    {
        if (_highContrast)
        {
            uint window = GetSysColor(5), text = GetSysColor(8);
            return new(window, window, window, text, text, text, text, GetSysColor(13));
        }
        return _lightTheme
            ? new(ColorRgb(252, 252, 252), ColorRgb(243, 243, 243), ColorRgb(237, 237, 237), ColorRgb(27, 27, 27),
                ColorRgb(96, 96, 96), ColorRgb(224, 224, 224), ColorRgb(200, 200, 200), _accentColor)
            : new(ColorRgb(44, 44, 44), ColorRgb(56, 56, 56), ColorRgb(50, 50, 50), ColorRgb(255, 255, 255),
                ColorRgb(206, 206, 206), ColorRgb(70, 70, 70), ColorRgb(80, 80, 80), _accentColor);
    }

    private void PaintPopup()
    {
        IntPtr dc = BeginPaint(_popup, out PAINTSTRUCT paint);
        IntPtr memory = IntPtr.Zero, bitmap = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try
        {
            if (dc == IntPtr.Zero || !GetClientRect(_popup, out RECT client)) return;
            int width = client.Right, height = client.Bottom;
            if (width <= 0 || height <= 0) return;

            if (paint.Paint.Top >= height - Scale(3))
            {
                DrawProgress(dc, width, height, Palette());
                return;
            }
            memory = CreateCompatibleDC(dc);
            bitmap = memory == IntPtr.Zero ? IntPtr.Zero : CreateCompatibleBitmap(dc, width, height);
            if (bitmap == IntPtr.Zero) return;
            oldBitmap = SelectObject(memory, bitmap);
            DrawPopup(memory, width, height);
            BitBlt(dc, 0, 0, width, height, memory, 0, 0, SRCCOPY);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memory, oldBitmap);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            if (dc != IntPtr.Zero) EndPaint(_popup, ref paint);
        }
    }

    private static void ConsumeInvalidatedRegion(IntPtr hwnd)
    {
        IntPtr dc = BeginPaint(hwnd, out PAINTSTRUCT paint);
        if (dc != IntPtr.Zero) EndPaint(hwnd, ref paint);
    }

    private void DrawPopup(IntPtr dc, int width, int height)
    {
        var colors = Palette();
        var all = new RECT { Right = width, Bottom = height };
        FillSolid(dc, all, colors.Background);
        if (!_roundedByDwm) FrameSolid(dc, all, colors.Border);
        if (_fonts is not { } fonts) return;

        SetBkMode(dc, 1);
        IntPtr previous = SelectObject(dc, fonts.Icon);
        try
        {
            var badge = new RECT { Left = Scale(14), Top = Scale(9), Right = Scale(38), Bottom = Scale(33) };
            DrawPill(dc, badge, colors.Hover, colors.Divider);
            DrawLabel(dc, "\uE8D7", badge, colors.Accent, true);
            SelectObject(dc, fonts.Hint);
            var close = CloseRect(width);
            var source = new RECT { Left = badge.Right + Scale(8), Top = badge.Top, Right = close.Left, Bottom = badge.Bottom };
            DrawLabel(dc, _source, source, colors.Secondary);
            if (_closeHover) DrawPill(dc, close, colors.Hover, colors.Divider);
            DrawLabel(dc, "×", close, colors.Text, true);

            int pillWidth = _locked ? Scale(74) : Scale(64);
            var paste = new RECT { Left = width - Scale(16) - pillWidth, Top = Scale(51), Right = width - Scale(16), Bottom = Scale(83) };
            DrawPill(dc, paste, _pressed && !_pressedClose ? colors.Pressed : colors.Hover, colors.Divider);
            string actionLabel = _locked ? (_verifying ? "..." : "Unlock") : "Paste";
            DrawLabel(dc, actionLabel, paste, colors.Text, true);
            SelectObject(dc, fonts.Code);
            var digits = new RECT { Left = Scale(16), Top = Scale(38), Right = paste.Left - Scale(8), Bottom = Scale(94) };
            DrawLabel(dc, _display, digits, colors.Text);
            DrawProgress(dc, width, height, colors);
        }
        finally { SelectObject(dc, previous); }
    }

    private static void DrawLabel(IntPtr dc, string text, RECT rect, uint color, bool centered = false)
    {
        SetTextColor(dc, color);
        DrawText(dc, text, text.Length, ref rect, DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX |
            DT_END_ELLIPSIS | (centered ? DT_CENTER : 0));
    }

    private void DrawProgress(IntPtr dc, int width, int height, PopupColors colors)
    {
        var bar = new RECT { Right = width, Top = height - Scale(3), Bottom = height };
        FillSolid(dc, bar, colors.Divider);
        bar.Right = (int)Math.Round(width * (_countdown.Remaining / PopupCountdown.Lifetime));
        FillSolid(dc, bar, colors.Accent);
    }

    private void DrawPill(IntPtr dc, RECT rect, uint fill, uint border)
    {
        var brush = CreateSolidBrush(fill);
        var pen = CreatePen(0, 1, border);
        var oldBrush = SelectObject(dc, brush);
        var oldPen = SelectObject(dc, pen);
        RoundRect(dc, rect.Left, rect.Top, rect.Right, rect.Bottom, Scale(12), Scale(12));
        SelectObject(dc, oldBrush);
        SelectObject(dc, oldPen);
        DeleteObject(brush);
        DeleteObject(pen);
    }

    private static void FillSolid(IntPtr dc, RECT rect, uint color)
    {
        IntPtr brush = CreateSolidBrush(color);
        if (brush == IntPtr.Zero) return;
        FillRect(dc, ref rect, brush);
        DeleteObject(brush);
    }

    private static void FrameSolid(IntPtr dc, RECT rect, uint color)
    {
        IntPtr brush = CreateSolidBrush(color);
        if (brush == IntPtr.Zero) return;
        FrameRect(dc, ref rect, brush);
        DeleteObject(brush);
    }

    private void DismissCore()
    {
        _cardGeneration++;
        _visible = false;
        _locked = false;
        _verifying = false;
        _onUnlock = null;
        _pressed = _hover = _closeHover = _pressedClose = false;
        if (_timer != UIntPtr.Zero) { KillTimer(_popup, _timer); _timer = UIntPtr.Zero; }
        if (_popup != IntPtr.Zero)
        {
            if (GetCapture() == _popup) ReleaseCapture();
            ShowWindow(_popup, 0);
        }
        _pressedTarget = default;
        _code = _display = _source = _rawSource = string.Empty;
        _fonts?.Dispose();
        _fonts = null;
    }

    private void VerifyAccess()
    {
        if (GetCurrentThreadId() != _uiThread)
            throw new InvalidOperationException("DesktopIntegration must be accessed on its UI thread.");
    }

    public void Dispose()
    {
        VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        DismissCore();
        if (_menuOpen) EndMenu();
        if (_host != IntPtr.Zero)
        {
            if (_wtsRegistered)
            {
                WTSUnRegisterSessionNotification(_host);
                _wtsRegistered = false;
            }
            var data = TrayData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
        }
        IsTrayAvailable = false;
        if (_popup != IntPtr.Zero) { DestroyWindow(_popup); _popup = IntPtr.Zero; }
        if (_host != IntPtr.Zero) { DestroyWindow(_host); _host = IntPtr.Zero; }
        if (_icon != IntPtr.Zero) { DestroyIcon(_icon); _icon = IntPtr.Zero; }
        if (_classRegistered) { UnregisterClass(_className, _module); _classRegistered = false; }
        if (_nativeRoot.IsAllocated) _nativeRoot.Free();
    }
}
