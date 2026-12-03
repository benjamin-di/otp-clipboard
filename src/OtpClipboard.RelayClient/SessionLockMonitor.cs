using System.Runtime.InteropServices;

namespace OtpClipboard.RelayClient;

/// <summary>
/// Thread-safe gate coordinating Windows session lock/unlock state with <see cref="RelayStreamClient"/>.
/// Locking cancels the active SSE stream token immediately; unlocking releases waiters with zero delay.
/// </summary>
internal sealed class SessionLockGate : IDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource _lockCts = new();
    private TaskCompletionSource<bool>? _unlockedTcs;
    private bool _locked;
    private bool _disposed;

    public bool IsLocked
    {
        get
        {
            lock (_sync) return _locked;
        }
    }

    public CancellationToken LockToken
    {
        get
        {
            lock (_sync) return _lockCts.Token;
        }
    }

    public void SetLocked(bool locked)
    {
        CancellationTokenSource? toCancel = null;
        TaskCompletionSource<bool>? toComplete = null;

        lock (_sync)
        {
            if (_disposed || _locked == locked) return;
            _locked = locked;
            if (locked)
            {
                toCancel = _lockCts;
                _unlockedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                _lockCts.Dispose();
                _lockCts = new CancellationTokenSource();
                toComplete = _unlockedTcs;
                _unlockedTcs = null;
            }
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
        }
        toComplete?.TrySetResult(true);
    }

    public Task WaitUntilUnlockedAsync(CancellationToken cancellationToken)
    {
        Task? waitTask;
        lock (_sync)
        {
            if (!_locked || _disposed) return Task.CompletedTask;
            waitTask = _unlockedTcs?.Task;
        }

        return waitTask is null ? Task.CompletedTask : waitTask.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        TaskCompletionSource<bool>? toComplete;
        CancellationTokenSource toDispose;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _locked = false;
            toComplete = _unlockedTcs;
            _unlockedTcs = null;
            toDispose = _lockCts;
        }

        toComplete?.TrySetResult(true);
        try { toDispose.Cancel(); } catch { }
        toDispose.Dispose();
    }
}

/// <summary>
/// Pure Win32 hidden message-only window that listens for <c>WM_WTSSESSION_CHANGE</c>
/// (<c>WTS_SESSION_LOCK</c> / <c>WTS_SESSION_UNLOCK</c>) on a background thread.
/// </summary>
internal sealed class SessionLockMonitor : IDisposable
{
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WTS_SESSION_LOCK = 0x7;
    private const uint WTS_SESSION_UNLOCK = 0x8;
    private const uint NOTIFY_FOR_THIS_SESSION = 0;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly Action<bool> _onLockChanged;
    private readonly Action<string>? _log;
    private readonly string _className = "OtpClipboard.RelayClient.SessionLock." + Guid.NewGuid().ToString("N");
    private readonly WindowProc _wndProc;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;

    private IntPtr _hwnd;
    private bool _wtsRegistered;
    private bool _disposed;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProc(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        internal uint Size, Style;
        internal IntPtr WndProc;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background;
        internal string? MenuName;
        internal string ClassName;
        internal IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        internal IntPtr Window;
        internal uint Message;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal POINT Point;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string name, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string cls, string title, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, UIntPtr wp, IntPtr lp);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, UIntPtr wp, IntPtr lp);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    private const int WtsCurrentSession = -1;
    private const int WtsSessionInfoEx = 25;
    private const int WtsSessionStateLock = 0;

    internal static bool ParseSessionLocked(ReadOnlySpan<byte> wtsInfoExBuffer)
    {
        // WTSINFOEXW layout: Level (0), Reserved (4), SessionId (8), SessionState (12), SessionFlags (16).
        if (wtsInfoExBuffer.Length < 20)
            return false;
        int level = BitConverter.ToInt32(wtsInfoExBuffer.Slice(0, 4));
        if (level != 1)
            return false;
        int sessionFlags = BitConverter.ToInt32(wtsInfoExBuffer.Slice(16, 4));
        return sessionFlags == WtsSessionStateLock;
    }

    internal static bool IsCurrentSessionLocked()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, WtsCurrentSession, WtsSessionInfoEx, out buffer, out uint bytes) ||
                buffer == IntPtr.Zero || bytes < 20)
            {
                return false;
            }
            byte[] header = new byte[20];
            Marshal.Copy(buffer, header, 0, 20);
            return ParseSessionLocked(header);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    private SessionLockMonitor(Action<bool> onLockChanged, Action<string>? log)
    {
        _onLockChanged = onLockChanged;
        _log = log;
        _wndProc = WndProc;
        _thread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "OtpRelaySessionLockMonitor",
        };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public static SessionLockMonitor? TryStart(Action<bool> onLockChanged, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(onLockChanged);
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            return new SessionLockMonitor(onLockChanged, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Warning: session lock monitor unavailable ({ex.GetType().Name}).");
            return null;
        }
    }

    private void RunMessageLoop()
    {
        IntPtr module = GetModuleHandle(null);
        bool classRegistered = false;
        try
        {
            var cls = new WNDCLASSEX
            {
                Size = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                Instance = module,
                ClassName = _className,
            };
            if (RegisterClassEx(ref cls) == 0)
            {
                _log?.Invoke($"Warning: RegisterClassEx failed ({Marshal.GetLastWin32Error()}); lock-aware disconnect disabled.");
                return;
            }
            classRegistered = true;

            _hwnd = CreateWindowEx(
                0, _className, "OTP Relay Session Monitor", 0,
                0, 0, 0, 0, HwndMessage, IntPtr.Zero, module, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                _log?.Invoke($"Warning: CreateWindowEx failed ({Marshal.GetLastWin32Error()}); lock-aware disconnect disabled.");
                return;
            }

            _wtsRegistered = WTSRegisterSessionNotification(_hwnd, NOTIFY_FOR_THIS_SESSION);
            if (!_wtsRegistered)
                _log?.Invoke("Warning: WTSRegisterSessionNotification failed; lock-aware disconnect disabled.");
            else if (IsCurrentSessionLocked())
                _onLockChanged(true);

            _ready.Set();

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            _ready.Set();
            IntPtr hwnd = Interlocked.Exchange(ref _hwnd, IntPtr.Zero);
            if (hwnd != IntPtr.Zero)
            {
                if (_wtsRegistered)
                {
                    WTSUnRegisterSessionNotification(hwnd);
                    _wtsRegistered = false;
                }
                DestroyWindow(hwnd);
            }
            if (classRegistered)
                UnregisterClass(_className, module);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, UIntPtr wp, IntPtr lp)
    {
        if (msg == WM_WTSSESSION_CHANGE)
        {
            uint change = unchecked((uint)wp.ToUInt64());
            if (change == WTS_SESSION_LOCK)
                _onLockChanged(true);
            else if (change == WTS_SESSION_UNLOCK)
                _onLockChanged(false);
            return IntPtr.Zero;
        }

        if (msg == WM_CLOSE)
        {
            if (_wtsRegistered)
            {
                WTSUnRegisterSessionNotification(hwnd);
                _wtsRegistered = false;
            }
            Interlocked.CompareExchange(ref _hwnd, IntPtr.Zero, hwnd);
            DestroyWindow(hwnd);
            return IntPtr.Zero;
        }

        if (msg == WM_DESTROY)
        {
            if (_wtsRegistered)
            {
                WTSUnRegisterSessionNotification(hwnd);
                _wtsRegistered = false;
            }
            Interlocked.CompareExchange(ref _hwnd, IntPtr.Zero, hwnd);
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wp, lp);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IntPtr hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }
}
