using System.Runtime.InteropServices;
using System.Text;

namespace WorkLog.Services;

/// <summary>
/// Desktop-pin z-order management: keeps the widget pinned directly ABOVE the
/// desktop layer (Progman/WorkerW) and below every ordinary window.
///
/// Note (deviation from "HWND_BOTTOM only", verified on Win11 26200): Win+D
/// raises Progman to the TOP of the z-order while ordinary windows are
/// minimized (the ToDesk remote session here keeps the desktop elevated even
/// more aggressively). A plain HWND_BOTTOM pin then leaves the widget BELOW the
/// desktop, i.e. hidden behind the wallpaper — the exact opposite of the
/// product spec ("Win+D 回桌面即可见"). Inserting directly above the topmost
/// desktop-layer window is correct in every state: desktop at the bottom →
/// widget at the bottom (below all ordinary windows); desktop raised by Win+D →
/// widget directly below the taskbar (visible on the desktop).
/// </summary>
public static class ZOrder
{
    // Plan constants: SetWindowPos insertion point + flags.
    public const int HwndBottom = 1;
    public const uint SwpNoMove = 0x0002;
    public const uint SwpNoSize = 0x0001;
    public const uint SwpNoActivate = 0x0010;

    // Extended window style: GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80
    // (keeps the widget out of Alt+Tab).
    public const int GwlExStyle = -20;
    public const int WsExToolwindow = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private const uint GW_HWNDPREV = 3;
    private const int HwndTop = 0;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    // GetWindowLongPtr/SetWindowLongPtr do not exist on 32-bit Windows; the
    // 32/64 dispatch below mirrors the classic GWLP thunk. The W-suffixed
    // entry points are exported by user32 on every modern Windows.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    private static bool IsDesktopWindow(IntPtr hWnd)
    {
        var sb = new StringBuilder(64);
        GetClassName(hWnd, sb, sb.Capacity);
        string cls = sb.ToString();
        return cls == "Progman" || cls == "WorkerW";
    }

    /// <summary>
    /// Topmost desktop-layer window in z-order (scan top → bottom). The widget is
    /// inserted directly above it. Falls back to HWND_BOTTOM if none is found.
    /// </summary>
    private static IntPtr FindTopmostDesktopWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (found != IntPtr.Zero)
                return false;
            if (IsDesktopWindow(h))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// True when the widget is DIRECTLY above the desktop layer (nothing between
    /// it and the topmost Progman/WorkerW). Used by the short-interval health
    /// timer: whenever the desktop layer moves (Win+D raises it; activating an
    /// ordinary window drops it back), the widget's pin goes stale and must be
    /// re-applied — but only when this check fails.
    /// </summary>
    public static bool IsDirectlyAboveDesktop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        IntPtr desktop = FindTopmostDesktopWindow();
        if (desktop == IntPtr.Zero)
            return true;   // no desktop layer → nothing to heal
        return GetWindow(desktop, GW_HWNDPREV) == hwnd;
    }

    /// <summary>
    /// True when the cursor currently sits inside the window's screen rectangle.
    /// Hardware truth (GetCursorPos/GetWindowRect), never stuck by the focus
    /// hand-off quirks of remote sessions (where IsActive/IsKeyboardFocusWithin
    /// can remain true forever). Used by the widget's z-order health timer to
    /// leave the window alone while the user is hovering/reading it.
    /// </summary>
    public static bool IsCursorInside(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        if (!GetCursorPos(out var pt) || !GetWindowRect(hwnd, out var rect))
        {
            return false;
        }
        return pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
    }

    /// <summary>
    /// Pins the window directly ABOVE the desktop layer — visible on the desktop
    /// (incl. after Win+D) yet below every ordinary window. SetWindowPos inserts
    /// the window BEHIND (below) hWndInsertAfter, so to land directly above the
    /// desktop layer we insert behind the window that currently sits above it
    /// (GW_HWNDPREV of the topmost Progman/WorkerW). SWP_NOACTIVATE: never steals
    /// focus from whatever the user is doing; SWP_NOMOVE|SWP_NOSIZE: position and
    /// size are untouched.
    /// </summary>
    public static bool PinToBottom(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        IntPtr insertAfter;
        IntPtr desktop = FindTopmostDesktopWindow();
        if (desktop != IntPtr.Zero)
        {
            insertAfter = GetWindow(desktop, GW_HWNDPREV);
            if (insertAfter == IntPtr.Zero)
                insertAfter = new IntPtr(HwndTop);   // desktop is the topmost window: go above it
        }
        else
        {
            insertAfter = new IntPtr(HwndBottom);    // no desktop layer found: HWND_BOTTOM fallback
        }
        return SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>
    /// Adds WS_EX_TOOLWINDOW so the widget never appears in Alt+Tab.
    /// Idempotent; never touches any other style bit.
    /// </summary>
    public static void AddToolWindowStyle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((style & WsExToolwindow) != 0)
            return;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style | WsExToolwindow));
    }
}
