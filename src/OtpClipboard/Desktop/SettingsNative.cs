using System.Runtime.InteropServices;

namespace OtpClipboard.Desktop;

/// <summary>
/// Additional Win32 P/Invokes and constants dedicated to <see cref="SettingsWindow"/>.
/// Strictly limited to window, standard-control, font, DPI, and scrolling APIs
/// (no clipboard or SendInput calls).
/// </summary>
internal static class SettingsNative
{
    internal const uint WM_CREATE = 0x0001;
    internal const uint WM_SIZE = 0x0005;
    internal const uint WM_SETFONT = 0x0030;
    internal const uint WM_GETMINMAXINFO = 0x0024;
    internal const uint WM_COMMAND = 0x0111;
    internal const uint WM_VSCROLL = 0x0115;
    internal const uint WM_CTLCOLOREDIT = 0x0133;
    internal const uint WM_CTLCOLORBTN = 0x0135;
    internal const uint WM_CTLCOLORDLG = 0x0136;
    internal const uint WM_CTLCOLORSTATIC = 0x0138;
    internal const uint WM_MOUSEWHEEL = 0x020A;

    internal const uint WS_OVERLAPPED = 0x00000000;
    internal const uint WS_CAPTION = 0x00C00000;
    internal const uint WS_SYSMENU = 0x00080000;
    internal const uint WS_THICKFRAME = 0x00040000;
    internal const uint WS_MINIMIZEBOX = 0x00020000;
    internal const uint WS_VSCROLL = 0x00200000;
    internal const uint WS_CLIPCHILDREN = 0x02000000;
    internal const uint WS_CHILD = 0x40000000;
    internal const uint WS_VISIBLE = 0x10000000;
    internal const uint WS_BORDER = 0x00800000;
    internal const uint WS_TABSTOP = 0x00010000;
    internal const uint WS_GROUP = 0x00020000;

    internal const uint WS_EX_CONTROLPARENT = 0x00010000;
    internal const uint WS_EX_CLIENTEDGE = 0x00000200;

    internal const uint BS_PUSHBUTTON = 0x00000000;
    internal const uint BS_DEFPUSHBUTTON = 0x00000001;
    internal const uint BS_AUTOCHECKBOX = 0x00000003;
    internal const uint BS_MULTILINE = 0x00002000;

    internal const uint SS_LEFT = 0x00000000;
    internal const uint SS_NOPREFIX = 0x00000080;

    internal const uint ES_LEFT = 0x00000000;
    internal const uint ES_AUTOHSCROLL = 0x00000080;

    internal const uint BM_GETCHECK = 0x00F0;
    internal const uint BM_SETCHECK = 0x00F1;
    internal const uint BM_CLICK = 0x00F5;
    internal const int BST_UNCHECKED = 0;
    internal const int BST_CHECKED = 1;

    internal const int BN_CLICKED = 0;
    internal const int BN_SETFOCUS = 6;
    internal const int EN_SETFOCUS = 0x0100;
    internal const int EN_CHANGE = 0x0300;

    internal const int IDOK = 1;
    internal const int IDCANCEL = 2;

    internal const int SW_SHOW = 5;
    internal const int SW_RESTORE = 9;

    internal const int COLOR_WINDOW = 5;
    internal const int COLOR_WINDOWTEXT = 8;
    internal const int COLOR_GRAYTEXT = 17;

    internal const int SM_CXVSCROLL = 2;

    internal const int SB_VERT = 1;
    internal const int SB_LINEUP = 0;
    internal const int SB_LINEDOWN = 1;
    internal const int SB_PAGEUP = 2;
    internal const int SB_PAGEDOWN = 3;
    internal const int SB_THUMBPOSITION = 4;
    internal const int SB_THUMBTRACK = 5;
    internal const int SB_TOP = 6;
    internal const int SB_BOTTOM = 7;

    internal const uint SIF_RANGE = 0x0001;
    internal const uint SIF_PAGE = 0x0002;
    internal const uint SIF_POS = 0x0004;
    internal const uint SIF_TRACKPOS = 0x0010;
    internal const uint SIF_ALL = SIF_RANGE | SIF_PAGE | SIF_POS | SIF_TRACKPOS;

    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_FRAMECHANGED = 0x0020;

    internal const uint EM_SETSEL = 0x00B1;
    internal const int FW_NORMAL = 400;
    internal const int FW_SEMIBOLD = 600;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SCROLLINFO
    {
        internal uint Size;
        internal uint Mask;
        internal int Min;
        internal int Max;
        internal uint Page;
        internal int Pos;
        internal int TrackPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MINMAXINFO
    {
        internal NativeMethods.POINT Reserved;
        internal NativeMethods.POINT MaxSize;
        internal NativeMethods.POINT MaxPosition;
        internal NativeMethods.POINT MinTrackSize;
        internal NativeMethods.POINT MaxTrackSize;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool IsDialogMessage(IntPtr hDlg, ref NativeMethods.MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr SendMessage(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool SetWindowText(IntPtr hwnd, string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(IntPtr hwnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    internal static extern bool EnableWindow(IntPtr hwnd, bool enable);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(IntPtr hwnd, out NativeMethods.RECT rect);

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    internal static extern bool AdjustWindowRectExForDpi(
        ref NativeMethods.RECT rect,
        uint style,
        bool menu,
        uint exStyle,
        uint dpi);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetSysColorBrush(int index);

    [DllImport("user32.dll")]
    internal static extern int SetScrollInfo(IntPtr hwnd, int bar, ref SCROLLINFO info, bool redraw);

    [DllImport("user32.dll")]
    internal static extern bool GetScrollInfo(IntPtr hwnd, int bar, ref SCROLLINFO info);

    [DllImport("user32.dll")]
    internal static extern bool ShowScrollBar(IntPtr hwnd, int bar, bool show);

    [DllImport("gdi32.dll")]
    internal static extern uint SetBkColor(IntPtr dc, uint color);

    internal static string ReadWindowText(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var buffer = new char[len + 1];
        int read = GetWindowText(hwnd, buffer, buffer.Length);
        return read > 0 ? new string(buffer, 0, read) : string.Empty;
    }
}
