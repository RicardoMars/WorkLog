using System.Runtime.InteropServices;

namespace WorkLog.Services;

/// <summary>
/// Best-effort Windows 11 acrylic backdrop via DWM.
/// Strictly optional: every failure path is silent and never affects the main window.
/// </summary>
public static class Dwm
{
    // DWMWA_SYSTEMBACKDROP_TYPE (Windows 11 22H2 build 22621+)
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWA_SYSTEMBACKDROP_TYPE_ACRYLIC = 3;
    private const int Win11_22H2_Build = 22621;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>
    /// True only when acrylic was enabled AND programmatically verified
    /// (Set returned 0 and Get read back ACRYLIC), or when DWM applied it on a
    /// previous attempt. Used by verification to branch assertions.
    /// </summary>
    public static bool IsAcrylicActive { get; private set; }

    /// <summary>
    /// Attempts to enable the acrylic system backdrop on <paramref name="hwnd"/>.
    /// Strictly best-effort: WORKLOG_SKIP_ACRYLIC=1, pre-22H2 builds, or any DWM
    /// failure all yield false without throwing.
    /// </summary>
    public static bool TryEnableAcrylic(IntPtr hwnd)
    {
        IsAcrylicActive = false;

        // Environment switch forces the gradient path (used by acceptance (a)).
        if (Environment.GetEnvironmentVariable("WORKLOG_SKIP_ACRYLIC") == "1")
            return false;

        // Acrylic backdrop requires Windows 11 22H2 (build 22621) or later.
        if (Environment.OSVersion.Version.Build < Win11_22H2_Build)
            return false;

        try
        {
            int value = DWMWA_SYSTEMBACKDROP_TYPE_ACRYLIC;
            int hrSet = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, sizeof(int));
            if (hrSet != 0)
                return false;

            int readBack = 0;
            int hrGet = DwmGetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref readBack, sizeof(int));
            if (hrGet != 0 || readBack != DWMWA_SYSTEMBACKDROP_TYPE_ACRYLIC)
                return false;

            IsAcrylicActive = true;
            return true;
        }
        catch
        {
            // Never let acrylic break the app.
            IsAcrylicActive = false;
            return false;
        }
    }
}
