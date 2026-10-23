using System.Diagnostics;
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
    /// <summary>todo 35 可靠性C：启动校验检测到坏库并已重建——ApplicationIdle 时经
    /// MainWidget 显示非侵入提示（便签尚在 base.OnStartup 创建，需先记下标记）。</summary>
    private bool _corruptionNoticed;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 崩溃日志最先安装：--seed/启动装配阶段的未处理异常也要落盘（写日志本身不抛）。
        CrashLog.Install(this);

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

        // 设置与主题必须在 base.OnStartup（StartupUri 解析 MainWidget.xaml）之前完成：
        // 主题覆盖同名资源 key 后，窗口 XAML 的 StaticResource/样式 Setter 的
        // DynamicResource 才能在解析时取到浅色系（todo 15）。
        var settingsService = new SettingsService();
        var settings = settingsService.Load();
        ApplyTheme(settings.Theme);

        // todo 35 可靠性C：数据库完整性校验（必须在 base.OnStartup 之前——损坏库会让
        // MainWidget 构造 EntryStore 建表/首次查询崩溃）。损坏 → 坏档改名备份 .corrupt-*
        // + 重建新库 + 记录标记（提示条在便签就绪后显示）；库完好/文件缺失零副作用。
        // CheckAndRepair 内部全程容错：任何失败静默返回，绝不拖垮启动流程。
        var integrity = DbIntegrity.CheckAndRepair(settings.ResolveDbPath());
        if (integrity.Repaired)
        {
            _corruptionNoticed = true;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 开机自启确保：Settings.AutoStart 为唯一事实来源（true→写 Run 值；false→删）。
        AutoStart.Ensure(settings.AutoStart);

        _tray = new TrayService(settingsService);

        // MainWidget（StartupUri）在 OnStartup 返回后才创建：等 ApplicationIdle 时
        // 其 hWnd 已就绪（SourceInitialized 已触发），再注册全局热键 + 排定静默更新检查。
        Dispatcher.BeginInvoke(RegisterHotkeyWhenReady, DispatcherPriority.ApplicationIdle);
        Dispatcher.BeginInvoke(ShowCorruptionNoticeIfNeeded, DispatcherPriority.ApplicationIdle);
        Dispatcher.BeginInvoke(ScheduleUpdateCheck, DispatcherPriority.ApplicationIdle);
        // todo 34 可靠性B：启动即自动备份（同步复制毫秒级；任何失败 BackupService 内部
        // 静默兜底，绝不影响启动流程）。
        Dispatcher.BeginInvoke(RunAutoBackup, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// 数据库损坏提示（todo 35 可靠性C）：启动校验已重建坏库 → 便签就绪后显示非侵入提示条
    /// "检测到数据文件异常，已备份坏档并重建，近期数据可能丢失"（复用 UpdateBanner 元素）。
    /// 便签缺失（极端时序）则静默丢弃——提示是尽力而为，绝不因此抛异常。
    /// </summary>
    private void ShowCorruptionNoticeIfNeeded()
    {
        if (!_corruptionNoticed)
        {
            return;
        }
        if (Application.Current.MainWindow is MainWidget widget)
        {
            widget.ShowCorruptionNotice();
        }
    }

    /// <summary>
    /// 启动自动备份（todo 34 可靠性B）：轮转备份实际库到 %APPDATA%\WorkLog\backups\
    /// （保留最近 5 份）+ 记录 LastBackupAt 到 settings。BackupService.AutoBackup 对
    /// 磁盘/权限失败完全静默（返回 null 不抛），此处无需额外 try/catch——备份失败
    /// 绝不崩溃、绝不阻塞启动。
    /// </summary>
    private void RunAutoBackup()
    {
        if (_corruptionNoticed)
        {
            // 本次启动刚检测到坏库并重建为空库：跳过轮转，避免把空库写成最新备份、
            // 逐步挤掉最近的好备份（坏档本身已由 DbIntegrity 备份为 .corrupt-*）。
            return;
        }
        BackupService.AutoBackup();
    }

    /// <summary>
    /// 静默更新检查（todo 33 可靠性A）：ApplicationIdle 后延迟 3s 在后台线程执行
    /// （不阻塞启动、不抢启动期网络资源），有新版才经 Dispatcher 回 UI 线程显示
    /// 非侵入提示条；无新版/网络失败/限流/解析失败完全静默，任何异常都绝不影响
    /// 应用其他功能、绝不崩溃。
    /// </summary>
    private void ScheduleUpdateCheck()
    {
        _ = Task.Run(CheckForUpdateAfterDelayAsync);
    }

    private static async Task CheckForUpdateAfterDelayAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var (updateAvailable, latestVersion, releaseUrl) = await UpdateChecker.CheckAsync().ConfigureAwait(false);
            if (!updateAvailable)
            {
                return;   // 无新版/网络失败/限流：完全静默
            }
            try
            {
                // BeginInvoke 返回可等待的 DispatcherOperation：fire-and-forget，丢弃结果。
                _ = Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (Application.Current.MainWindow is MainWidget widget)
                    {
                        widget.ShowUpdateBanner(latestVersion, releaseUrl);
                    }
                });
            }
            catch
            {
                // 应用正在退出、Dispatcher 已关闭：丢弃本次提示。
            }
        }
        catch
        {
            // 更新检查任何异常都必须静默（网络失败绝不崩溃）。
        }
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
            // 与正常启动同一路径解析（todo 15）：--seed 也写入用户配置的数据库。
            var settings = new SettingsService();
            var store = new EntryStore(settings.Load().ResolveDbPath());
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

    /// <summary>后台线程：等待唤起信号，转回 UI 线程执行唤起行为。
    /// 每次循环重读 _showSignal（可被置 null）+ 捕获 ObjectDisposedException：
    /// 设置变更重启路径会 Dispose 信号量，阻塞中的 WaitOne 可能抛异常——绝不能让
    /// 后台线程的未处理异常打断重启/退出流程。</summary>
    private void ShowSignalLoop()
    {
        while (true)
        {
            var signal = _showSignal;
            if (signal is null)
            {
                return;
            }
            bool signaled;
            try
            {
                signaled = signal.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return;   // 重启/退出路径已 Dispose：线程正常结束
            }
            if (!signaled)
            {
                return;
            }
            try
            {
                Application.Current.Dispatcher.BeginInvoke(WakeUpWidget);
            }
            catch (TaskCanceledException)
            {
                // 应用正在退出、Dispatcher 已关闭：丢弃本次唤起。
                return;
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
        // 设置变更重启路径（RestartForSettingsChange）已 Dispose 并把字段置 null，跳过。
        _hotkey?.Dispose();
        _tray?.Dispose();
        _showSignal?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// 设置变更（DbPath/Theme）后的自动重启（todo 15 设置中心）：
    /// 1) 先启动新进程（成功才继续，失败返回 false 由调用方回滚设置并提示）；
    /// 2) 释放 Mutex（新进程成为首实例的关键——新进程可能在重试窗口内争抢单实例锁，
    ///    故 Mutex 必须最先释放）；
    /// 3) 依次释放信号量/热键/托盘（后台信号线程已在 ShowSignalLoop 内安全兜底）；
    /// 4) Shutdown() 结束当前进程。新进程启动时 Mutex 已释放 → 正常成为首实例。
    /// </summary>
    internal bool RestartForSettingsChange()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        }
        catch
        {
            // 启动新进程失败：不动现有资源，由调用方回滚设置并提示。
            return false;
        }

        _mutex?.Dispose();
        _mutex = null;
        _showSignal?.Dispose();
        _showSignal = null;
        _hotkey?.Dispose();
        _hotkey = null;
        _tray?.Dispose();
        _tray = null;
        Shutdown();
        return true;
    }

    /// <summary>
    /// 主题生效（todo 15）：Theme=="light" 时用 App.xaml 的 *Light 变体覆盖同名资源 key。
    /// 必须在任何窗口 XAML 解析之前调用（OnStartup 内、base.OnStartup 之前），
    /// 窗口/模板的 StaticResource 与样式 Setter 的 DynamicResource 才能在解析时取到浅色系。
    /// </summary>
    private static void ApplyTheme(string theme)
    {
        if (!string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var r = Current.Resources;
        r["CardGradientBrush"] = r["CardGradientBrushLight"];
        r["TextPrimaryBrush"] = r["TextPrimaryBrushLight"];
        r["TextSecondaryBrush"] = r["TextSecondaryBrushLight"];
        r["TextPlaceholderBrush"] = r["TextPlaceholderBrushLight"];
        r["CardBorderBrush"] = r["CardBorderBrushLight"];
        r["InputBackgroundBrush"] = r["InputBackgroundBrushLight"];
        r["ToastBackgroundBrush"] = r["ToastBackgroundBrushLight"];
        r["AcrylicTintBrush"] = r["AcrylicTintLightBrush"];
        r["WindowBackgroundBrush"] = r["WindowBackgroundBrushLight"];   // todo 25 普通窗口底色
    }
}
