using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using WorkLog.Services;
using WorkLog.Views;
// WPF + WinForms 双启用：Application 有二义性，按项目约定用 using 别名（禁整体 using System.Windows.Forms;）
using Application = System.Windows.Application;

namespace WorkLog;

/// <summary>
/// 应用入口（todo 8/9/10 装配）：--seed 调试参数（最先执行）→ 单实例检查（Mutex + 命名事件唤起）
/// → 开机自启确保（Settings.AutoStart 唯一事实来源）→ 托盘常驻 → 全局热键注册。
/// ShutdownMode=OnExplicitShutdown——仅托盘"退出"结束进程；便签窗口无边框无关闭按钮，
/// 隐藏/显示完全由托盘与热键驱动。
/// 契约（Metis F9）：热键/自启修改在 settings.json 后下次启动生效，无热重载。
/// </summary>
public partial class App : Application
{
    // 会话内命名对象（Local\ 前缀隔离不同登录会话）。
    private const string MutexName = @"Local\WorkLog_SingleInstance";
    private const string ShowSignalName = @"Local\WorkLog_ShowSignal";

    private Mutex? _mutex;            // 持有引用防 GC：首实例存续期间互斥必须有效。
    private EventWaitHandle? _showSignal;
    private TrayService? _tray;
    private HotkeyService? _hotkey;

    protected override void OnStartup(StartupEventArgs e)
    {
        // --seed 调试参数最先执行（单实例检查之前）：用独立短生命周期连接逐条写入后立即
        // 退出——不获取 Mutex、不触发显示信号、不创建任何窗口，避免与运行中实例互撞；
        // 正常启动无该参数则完全惰性。
        if (TryHandleSeedArg(e.Args))
        {
            return;
        }

        // 单实例检查必须先于 base.OnStartup：StartupUri 的 MainWidget 在 base.OnStartup
        // 内创建，二次启动绝不能产生第二个窗口（即使一闪而过）。
        if (!TryAcquireSingleInstance())
        {
            Environment.Exit(0);
            return;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 开机自启确保：Settings.AutoStart 为唯一事实来源（true→写 Run 值；false→删）。
        var settings = new SettingsService();
        AutoStart.Ensure(settings.Load().AutoStart);

        _tray = new TrayService(settings);

        // MainWidget（StartupUri）在 OnStartup 返回后才创建：等 ApplicationIdle 时
        // 其 hWnd 已就绪（SourceInitialized 已触发），再注册全局热键。
        Dispatcher.BeginInvoke(RegisterHotkeyWhenReady, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// 解析 --seed &lt;json路径&gt;（args 中任意位置，大小写不敏感）。存在则执行预置写入并
    /// 退出；无该参数返回 false，正常启动完全惰性。损坏 JSON 由 SeedLoader 内部兜底（0 条）；
    /// 文件缺失视为调用错误，非零退出以便脚本感知。
    /// </summary>
    private static bool TryHandleSeedArg(string[] args)
    {
        string? seedPath = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--seed", StringComparison.OrdinalIgnoreCase))
            {
                seedPath = args[i + 1];
                break;
            }
        }
        if (seedPath is null)
        {
            return false;
        }

        try
        {
            var store = new EntryStore(); // 构造即 CreateDirectory + 建表。
            SeedLoader.LoadFromFile(store, seedPath);
            Environment.Exit(0);
        }
        catch (IOException)
        {
            // 文件缺失/不可读：调试辅助失败即失败退出，不弹窗、不启动主流程。
            Environment.Exit(1);
        }
        return true;
    }

    /// <summary>
    /// 单实例：首实例创建互斥 + 命名事件，起后台线程等待"唤起"信号；
    /// 非首实例重试（≤3 次，间隔 500ms）向首实例发信号后退出，绝不接管成为第二实例。
    /// </summary>
    private bool TryAcquireSingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (createdNew)
        {
            // ManualReset=false（AutoReset）：一次 Set 对应一次唤起。
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
            var waiter = new Thread(ShowSignalLoop) { IsBackground = true, Name = "WorkLogShowSignal" };
            waiter.Start();
            return true;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ShowSignalName);
                signal.Set();
                break;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // 首实例恰在退出、事件已销毁：等待后重试。
                Thread.Sleep(500);
            }
        }
        return false; // 重试仍失败也直接退出（调用方 Environment.Exit）。
    }

    /// <summary>后台线程：等待唤起信号，转回 UI 线程执行唤起行为。</summary>
    private void ShowSignalLoop()
    {
        while (_showSignal is not null && _showSignal.WaitOne())
        {
            try
            {
                Application.Current.Dispatcher.BeginInvoke(WakeUpWidget);
            }
            catch (TaskCanceledException)
            {
                // 应用正在退出、Dispatcher 已关闭：丢弃本次唤起。
                break;
            }
        }
    }

    /// <summary>唤起行为：显示便签 + 前置 + 聚焦输入框（与热键唤起同一路径）。</summary>
    private void WakeUpWidget()
    {
        if (_hotkey is not null)
        {
            _hotkey.WakeUp();
            return;
        }

        // 信号早于热键注册到达（启动窗口期）：直接唤起，热键随后照常注册。
        if (Application.Current.MainWindow is not MainWidget widget)
        {
            return;
        }
        if (!widget.IsVisible)
        {
            widget.Show();
            widget.FadeIn();
        }
        widget.Activate();
        widget.FocusInput();
    }

    private void RegisterHotkeyWhenReady()
    {
        // ApplicationIdle 时 StartupUri 窗口必然已创建（base.OnStartup 同步完成）。
        if (Application.Current.MainWindow is not MainWidget widget || _tray is null)
        {
            return;
        }
        // 契约（Metis F9）：热键从 settings.json 读取，启动时解析一次，修改后下次启动生效。
        _hotkey = new HotkeyService(widget, _tray, new SettingsService().Load());
        _hotkey.Register();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 托盘"退出"路径已在 OnExitClicked 释放图标；此处兜底防泄漏。
        _hotkey?.Dispose();
        _tray?.Dispose();
        _showSignal?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
