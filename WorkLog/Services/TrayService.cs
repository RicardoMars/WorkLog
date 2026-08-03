using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using WorkLog.Views;
// WPF + WinForms 双启用：所有 WinForms 类型一律经 using 别名引入（项目约定，禁整体 using System.Windows.Forms;）
using Application = System.Windows.Application;
using ContextMenuStrip = System.Windows.Forms.ContextMenuStrip;
using NotifyIcon = System.Windows.Forms.NotifyIcon;
using ToolStripMenuItem = System.Windows.Forms.ToolStripMenuItem;
using ToolTipIcon = System.Windows.Forms.ToolTipIcon;

namespace WorkLog.Services;

/// <summary>
/// 托盘常驻服务（todo 8）：NotifyIcon + 上下文菜单 + 双击切换显隐 + 热键失败气泡。
/// 全应用唯一通知场景 = 热键注册失败气泡（Metis F14），其余菜单项不产生任何通知。
/// 显隐切换只 Show()/Hide() 窗口，不销毁（位置状态保留）；退出时 Dispose NotifyIcon。
/// </summary>
public sealed class TrayService : IDisposable
{
    private NotifyIcon? _icon;
    private ToolStripMenuItem? _toggleItem;
    private ToolStripMenuItem? _autoStartItem;
    private readonly SettingsService _settings;
    private readonly SettingsData _data;

    public TrayService(SettingsService settings)
    {
        _settings = settings;
        // 缺失/损坏文件回退默认值；AutoStart 默认 true（与计划契约一致）。
        _data = _settings.Load();
        CreateTrayIcon();

        // StartupUri 机制下 MainWindow 在 OnStartup 之后才创建：等启动完成再订阅
        // 可见性，使菜单"显示/隐藏便签"勾选态始终反映便签显隐（含 todo 9 热键唤起路径）。
        Application.Current.Dispatcher.BeginInvoke(
            SubscribeWidgetVisibility, DispatcherPriority.ApplicationIdle);
    }

    private void CreateTrayIcon()
    {
        _icon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "工作日志", // 托盘悬停提示（UIA 名，smoke.ps1 经 FocusedElement 定位）
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        // 双击托盘图标 -> 切换便签显隐。
        _icon.DoubleClick += (_, _) => ToggleVisibility();
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();

        _toggleItem = new ToolStripMenuItem("显示/隐藏便签") { Checked = true };
        _toggleItem.Click += (_, _) => ToggleVisibility();
        menu.Items.Add(_toggleItem);

        var weekSummaryItem = new ToolStripMenuItem("本周汇总");
        weekSummaryItem.Click += (_, _) => OpenSummary("week");
        menu.Items.Add(weekSummaryItem);

        var monthSummaryItem = new ToolStripMenuItem("本月汇总");
        monthSummaryItem.Click += (_, _) => OpenSummary("month");
        menu.Items.Add(monthSummaryItem);

        // todo 15：托盘"设置"菜单 → 设置中心（数据库路径/热键/自启/锁定/主题/自动收缩/标题）。
        var settingsItem = new ToolStripMenuItem("设置");
        settingsItem.Click += (_, _) => OpenSettingsWindow();
        menu.Items.Add(settingsItem);

        _autoStartItem = new ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            Checked = _data.AutoStart,
        };
        _autoStartItem.Click += OnAutoStartClicked;
        menu.Items.Add(_autoStartItem);

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += OnExitClicked;
        menu.Items.Add(exitItem);

        return menu;
    }

    /// <summary>显隐切换：只 Show()/Hide() 窗口，不销毁（位置状态保留）。</summary>
    private void ToggleVisibility()
    {
        if (Application.Current.MainWindow is not MainWidget widget)
        {
            return;
        }

        if (widget.IsVisible)
        {
            widget.FadeOutAndHide();
        }
        else
        {
            widget.Show();
            widget.FadeIn();
        }
    }

    /// <summary>
    /// 打开 SummaryWindow 并选择对应 Tab（与 MainWidget.OpenSummary 同语义）：
    /// 窗口实例经 MainWidget.SharedSummaryWindow 单例复用（托盘与便签共用同一实例，
    /// 不各自 new）。todo 29：不设 Owner 关系（独立顶层窗口，不受主窗口 HWND_BOTTOM
    /// 钉底 z 序牵连被压底）；主窗口仅作级联定位锚点。
    /// </summary>
    private void OpenSummary(string tab)
    {
        var win = MainWidget.SharedSummaryWindow;
        if (win is not { IsVisible: true })
        {
            win = new SummaryWindow();
            MainWidget.SharedSummaryWindow = win;
            if (win is SummaryWindow summary)
            {
                summary.PositionAnchor = Application.Current.MainWindow;
            }
            win.Show();
        }
        else
        {
            if (win.WindowState == WindowState.Minimized)
            {
                win.WindowState = WindowState.Normal;
            }
            win.Activate();
        }
        if (win is SummaryWindow summary2)
        {
            summary2.SelectedTab = tab;
        }
    }

    private void SubscribeWidgetVisibility()
    {
        if (Application.Current.MainWindow is not MainWidget widget)
        {
            return;
        }

        // Hide() 在淡出完成后才执行，故 IsVisibleChanged 触发时勾选态即最终显隐。
        widget.IsVisibleChanged += (_, _) =>
        {
            if (_toggleItem is not null)
            {
                _toggleItem.Checked = widget.IsVisible;
            }
        };
    }

    /// <summary>
    /// 打开设置中心（todo 15）：单例 static 复用（与 SummaryWindow 同一模式）。
    /// todo 29：不设 Owner 关系——设置窗口为独立顶层窗口，不再跟随主窗口
    /// HWND_BOTTOM 钉底被压底（旧行为：主窗口每次重钉把 owned 子窗口一起压底，
    /// 导致设置/Cover 在移动中突然掉到最底层）；主窗口仅作级联定位锚点。
    /// </summary>
    private static SettingsWindow? _settingsWindow;

    private void OpenSettingsWindow()
    {
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow();
        // 仅定位：不建立 Owner 隶属关系（生命周期独立，不随主窗口显隐/钉底）。
        _settingsWindow.PositionAnchor = Application.Current.MainWindow;
        _settingsWindow.Show();
    }

    private void OnAutoStartClicked(object? sender, EventArgs e)
    {
        if (_autoStartItem is null)
        {
            return;
        }

        _data.AutoStart = _autoStartItem.Checked;
        _settings.Save(_data);
        // 注册表 HKCU\...\CurrentVersion\Run "WorkLog" 值的写/删与 settings.json 同步
        // （todo 9 AutoStart 服务）：用户关闭后 settings.AutoStart=false 被持久化，
        // 下次启动 Ensure(false) 删除/不再写回，绝不被"键缺失->默认写入"逻辑重新打开。
        AutoStart.Ensure(_autoStartItem.Checked);
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        // 先撤下并释放图标（含 Icon 句柄），再淡出退出（ShutdownMode=OnExplicitShutdown：仅托盘"退出"结束进程）。
        if (_icon is not null)
        {
            var icon = _icon.Icon;
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
            icon?.Dispose();
        }

        if (Application.Current.MainWindow is MainWidget widget)
        {
            widget.FadeOutAndClose();
            widget.Closed += (_, _) => Application.Current.Shutdown();
        }
        else
        {
            Application.Current.Shutdown();
        }
    }

    /// <summary>
    /// 热键注册失败气泡（todo 9 注册失败时调用）——全应用唯一通知场景（Metis F14）。
    /// </summary>
    public void ShowHotkeyFailureBalloon()
    {
        if (_icon is null)
        {
            return;
        }

        _icon.ShowBalloonTip(1000, "工作日志", "热键注册失败，可在 %APPDATA%\\WorkLog\\settings.json 修改", ToolTipIcon.Warning);
    }

    private static Icon LoadAppIcon()
    {
        // 首选程序集资源路径；当前 csproj 未把 app.ico 标为 Resource 时会抛异常，
        // 回退到 exe 内嵌图标（ApplicationIcon 已将 Assets\app.ico 编入 exe）。
        try
        {
            using var stream = Application.GetResourceStream(new Uri("Assets/app.ico", UriKind.Relative))?.Stream;
            if (stream is not null)
            {
                return new Icon(stream);
            }
        }
        catch (IOException)
        {
            // 非 Resource 项：走 exe 内嵌图标。
        }
        catch (InvalidOperationException)
        {
            // 同上，极端启动态兜底。
        }

        if (Environment.ProcessPath is string exePath && File.Exists(exePath))
        {
            return Icon.ExtractAssociatedIcon(exePath) ?? SystemIcons.Application;
        }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_icon is not null)
        {
            var icon = _icon.Icon;
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
            icon?.Dispose();
        }
    }
}
