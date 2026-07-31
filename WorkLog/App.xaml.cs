using System.Windows;
using WorkLog.Services;
// WPF + WinForms 双启用：Application 有二义性，按项目约定用 using 别名（禁整体 using System.Windows.Forms;）
using Application = System.Windows.Application;

namespace WorkLog;

/// <summary>
/// 应用入口：装配托盘常驻服务（todo 8）。
/// ShutdownMode=OnExplicitShutdown——仅托盘"退出"结束进程；便签窗口无边框无关闭按钮，
/// 隐藏/显示完全由托盘与热键（todo 9）驱动。
/// </summary>
public partial class App : Application
{
    private TrayService? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // StartupUri 的 MainWidget 在 OnStartup 之后创建；TrayService 内部延迟订阅其可见性。
        _tray = new TrayService(new SettingsService());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 托盘"退出"路径已在 OnExitClicked 释放图标；此处兜底防泄漏。
        _tray?.Dispose();
        base.OnExit(e);
    }
}
