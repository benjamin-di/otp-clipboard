using System.ComponentModel;
using System.Runtime.InteropServices;
using static OtpClipboard.Desktop.NativeMethods;

namespace OtpClipboard.Desktop;

/// <summary>
/// Hidden top-level Win32 message host window for the STA UI loop.
/// Adapted from wzp100/OtpClipboard (MIT).
/// </summary>
internal sealed class DesktopHostWindow : IDisposable
{
    private const string ClassName = "OtpClipboard.DesktopHost";
    // Shared window class outlives individual instances; keep the WndProc delegate rooted statically
    // so subsequent instances reusing ERROR_CLASS_ALREADY_EXISTS never invoke a GC'd thunk.
    private static readonly WindowProc StaticWindowProc = WndProc;
    private readonly uint _uiThread;
    private IntPtr _handle;
    private bool _disposed;

    public DesktopHostWindow()
    {
        _uiThread = GetCurrentThreadId();
        try
        {
            var windowClass = new WNDCLASSEX
            {
                Size = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(StaticWindowProc),
                Instance = GetModuleHandle(null),
                ClassName = ClassName,
            };
            if (RegisterClassEx(ref windowClass) == 0 && Marshal.GetLastWin32Error() != 1410)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            _handle = CreateWindowEx(
                WS_EX_TOOLWINDOW,
                ClassName,
                "OTP Clipboard Host",
                WS_POPUP,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, windowClass.Instance, IntPtr.Zero);
            if (_handle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IntPtr Handle => _handle;
    public bool IsMessageThread => GetCurrentThreadId() == _uiThread;

    public void PostClose()
    {
        if (!_disposed && _handle != IntPtr.Zero)
            PostMessage(_handle, WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);
    }

    public void WaitForMessage(WaitHandle wake) =>
        MsgWaitForMultipleObjects(1, [wake.SafeWaitHandle.DangerousGetHandle()], false, Infinite, QS_ALLINPUT);

    /// <summary>
    /// Drains all queued Win32 messages. Returns false once WM_QUIT is received.
    /// </summary>
    public bool PumpPendingMessages(SettingsWindow? settings = null)
    {
        while (PeekMessage(out MSG message, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            if (message.Message == WM_QUIT) return false;
            if (settings?.Preprocess(ref message) == true) continue;
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
        return true;
    }

    private static IntPtr WndProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam)
    {
        if (message == WM_CLOSE)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle != IntPtr.Zero)
        {
            DestroyWindow(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
