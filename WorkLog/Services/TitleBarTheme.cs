using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WorkLog.Services;

/// <summary>
/// Title-bar theming + foreground activation for the standard (non-layered)
/// settings/cover windows (todo 26).
/// ① Title bar color follows the APP theme instead of the Windows system theme:
///    DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE=20) forces the dark
///    title bar (value 1) or light title bar (value 0); text color adapts
///    automatically. Pre-20H1 builds (1809/1903/1909) accept the attribute
///    under id 19, used as fallback when 20 fails.
/// ② Windows' foreground lock can reject SetForegroundWindow when the calling
///    process is not the foreground one; attaching our input queue to the
///    current foreground window's thread makes the request legal. This is
///    standard-window behavior (front on open, click-to-front) — NOT Topmost.
/// </summary>
public static class TitleBarTheme
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 1809+; pre-20H1 variant is 19).
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    /// <summary>
    /// Sets the title bar (and border) dark/light to match the app theme.
    /// Best-effort: any DWM failure is silently ignored — never break the window.
    /// </summary>
    public static void Apply(Window window, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            int value = dark ? 1 : 0;
            int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
            if (hr != 0)
            {
                // 1809/1903/1909 accept the attribute only under id 19.
                _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
            }
        }
        catch
        {
            // Title-bar theming must never crash window creation.
        }
    }

    /// <summary>
    /// Brings a just-opened window to the foreground (normal standard-window
    /// behavior; NOT Topmost). Uses window.Activate() plus the AttachThreadInput
    /// trick so SetForegroundWindow succeeds even when a foreign process
    /// currently owns the foreground.
    /// </summary>
    public static void ActivateToForeground(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            window.Activate();

            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd)
            {
                return;
            }

            uint currentThread = GetCurrentThreadId();
            uint fgThread = 0;
            bool attached = false;
            if (fg != IntPtr.Zero)
            {
                fgThread = GetWindowThreadProcessId(fg, out _);
                attached = fgThread != currentThread && AttachThreadInput(currentThread, fgThread, true);
            }

            BringWindowToTop(hwnd);
            _ = SetForegroundWindow(hwnd);
            // Second call right after helps on systems where the first is ignored.
            _ = SetForegroundWindow(hwnd);

            if (attached)
            {
                _ = AttachThreadInput(currentThread, fgThread, false);
            }
        }
        catch
        {
            // Best-effort activation: never crash window creation.
        }
    }
}
