using Microsoft.Win32;

namespace WorkLog.Services;

/// <summary>
/// 开机自启（todo 9）：注册表 HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// 值 "WorkLog" = 带引号的 exe 路径（Metis F11：含空格路径必须加引号，
/// 运行时用 Environment.ProcessPath 取实际路径）。
/// 以 Settings.AutoStart 为唯一事实来源：true → 确保 Run 值存在；
/// false → 确保值删除（用户托盘关闭后绝不被"键缺失→默认写入"逻辑重新打开）。
/// 契约（Metis F9）：修改在下次启动生效。
/// </summary>
public static class AutoStart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WorkLog";

    /// <summary>
    /// 使注册表状态与 Settings.AutoStart 一致（幂等）：true → 写入带引号路径；
    /// false → 删除值。注册表不可访问时静默（自启失败不影响应用主功能）。
    /// </summary>
    public static void Ensure(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return;
            }
            if (enabled)
            {
                key.SetValue(ValueName, QuotedExePath());
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 注册表写入失败静默：开机自启是增强项，不应拖垮主功能。
        }
    }

    /// <summary>带引号的当前 exe 路径（如 "D:\...\WorkLog.exe"）。</summary>
    public static string QuotedExePath()
    {
        string exe = Environment.ProcessPath
                     ?? Environment.GetCommandLineArgs()[0];
        return $"\"{exe}\"";
    }
}
