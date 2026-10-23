using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using WorkLog.Models;
using WorkLog.Services;
// WPF + WinForms 双启用：隐式 using 带入 System.Windows.Forms，以下类型与 WPF 同名，
// 按项目约定用 using 别名消歧（禁整体 using System.Windows.Forms;）。
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace WorkLog.Views;

/// <summary>
/// 便签卡片窗口：透明无边框圆角半透明卡片 + 200ms 淡入淡出 + 桌面吸附
/// （HWND_BOTTOM 钉底、WS_EX_TOOLWINDOW、焦点守卫定时器、拖动记忆、显示器变更钳制）
/// + 今日记录视图（回车即存、今日列表、空态提示、内联删除确认、统计行与汇总按钮）
/// + 悬停展开/收起（todo 11：平时仅顶部细标题条，移入立即展开 150ms，移出 0.8s 延时收起，
/// 键盘焦点在窗口内（正在输入）时不收起）。
/// </summary>
public partial class MainWidget : Window
{
    // ---- 悬停展开/收起常量（todo 11）----
    /// <summary>默认便签标题（todo 15：可经设置中心改为自定义标题）。</summary>
    private const string DefaultWidgetTitle = "📋 工作日志";
    /// <summary>展开/收起高度动画时长（ms）。</summary>
    private const double ExpandAnimMilliseconds = 150;
    /// <summary>内容区淡出/淡入时长（ms，todo 19 两阶段抽屉动画）。</summary>
    private const double ContentFadeMilliseconds = 60;
    /// <summary>鼠标移出后到收起的延时（ms）。</summary>
    private const double CollapseDelayMilliseconds = 800;
    /// <summary>z 序自愈的空闲守卫时长（todo 29）：距上次真实输入超过该时长才允许
    /// 定时器重钉。打字/拖动会逐次刷新 _lastInteractionAt（见构造器），正在输入中
    /// 绝不被打断；此值从 60s 收紧到 10s——旧值下"用户点过便签后失焦未重钉"的
    /// 异常置顶要等最多 60s 才自愈，用户感知为"时而显示在最顶层"。</summary>
    private static readonly TimeSpan HealthRepinIdle = TimeSpan.FromSeconds(10);

    private readonly SettingsService _settingsService = new();
    private readonly SettingsData _settings;
    private readonly DispatcherTimer _repinTimer;
    private readonly DispatcherTimer _desktopHealthTimer;
    private readonly DispatcherTimer _collapseTimer;
    private readonly EntryStore _store;
    /// <summary>收起态标题（todo 15：自定义标题；展开态 = 标题 + 日期/条数后缀）。</summary>
    private readonly string _collapsedTitle;
    /// <summary>当前处于"删除？[删除][取消]"确认态的条目 Id 集合（todo 13：删除/取消/列表重建后
    /// 据此恢复其他行的确认态，避免 RefreshAll 重建容器时全部丢失）。</summary>
    private readonly HashSet<long> _confirmingIds = new();
    private bool _restoreRetryScheduled;   // Loaded 优先级兜底重试是否已排队（防无限重试）
    /// <summary>当前处于行内编辑态的行 Id（null = 无编辑；同一时刻只允许一行编辑）。</summary>
    private long? _editingId;
    private DateTime _lastInteractionAt;
    private bool _allowDirectClose;

    // ---- 更新提示条（todo 33 可靠性A）----
    /// <summary>GitHub Releases 页兜底地址（响应缺 html_url 时用于打开浏览器）。</summary>
    private const string DefaultUpdateReleaseUrl = "https://github.com/RicardoMars/WorkLog/releases";
    /// <summary>更新提示条是否已显示（检测到新版后置位；SetContentVisibility 展开时
    /// 据此恢复可见——无新版时提示条永远 Collapsed、不占空间）。</summary>
    private bool _bannerShown;
    /// <summary>收起态收到新版提示的待重测标记：下一轮展开链阶段 2（内容可见后）重测
    /// 含提示条的展开高度并应用，避免提示条把底行内容挤出窗口。</summary>
    private bool _bannerHeightPending;
    /// <summary>提示条点击打开的 GitHub Releases 页 URL。</summary>
    private string _updateReleaseUrl = DefaultUpdateReleaseUrl;

    // ---- 展开/收起双状态（todo 11）----
    private double _expandedHeight;      // 展开态窗口高度（内容自然高，RefreshAll/OnLoaded 后缓存）
    private double _collapsedHeight;     // 收起态窗口高度（标题行 + 上下 32px 投影空间）
    private bool _isExpanded;            // 当前是否展开（收起动画 Completed 后内容区才折叠）
    private string _fullTitle = DefaultWidgetTitle;   // 展开态完整标题（📋 工作日志 · M月d日 周X · N 条）

    // ---- 两阶段抽屉动画链状态（todo 19）----
    /// <summary>动画链阶段：None = 无动画稳定态；其余 = 进行中的链与阶段。
    /// 驱动 FocusInput 的"链完成后聚焦"（热键唤起时内容区尚 Collapsed、即刻聚焦会落空）。</summary>
    private enum AnimStage
    {
        None,
        ExpandHeight,     // 展开链：窗口高度动画（内容仍 Collapsed，仅标题行+背景参与布局）
        ExpandFadeIn,     // 展开链：内容区淡入
        CollapseFadeOut,  // 收起链：内容区淡出（Opacity 1→0，无重排）
        CollapseHeight,   // 收起链：窗口高度动画（内容已折叠）
    }

    /// <summary>动画链代际令牌（todo 19）：每次取消/开始新链时自增。各链 Completed 处理器
    /// 捕获启动时令牌，令牌不匹配（链已被打断/替换——展开中再收起、收起中再展开）则一律
    /// 不执行收尾，保证被中断后由新链接管、最终态一致（展开=内容可见+完整高度+投影；
    /// 收起=标题行高度+投影）。</summary>
    private int _animToken;
    private AnimStage _animStage = AnimStage.None;
    /// <summary>待聚焦标记（todo 19）：热键/单实例唤起（FocusInput）在展开链进行中设置，
    /// 由展开链最终 Completed 执行聚焦（此时内容区已可见、Focus 才有效）。</summary>
    private bool _pendingFocusRequest;
    /// <summary>动画期间投影是否已临时移除（todo 19）：保证移除/恢复各只生效一次。</summary>
    private bool _shadowRemoved;
    private UIElement[]? _contentElements;
    /// <summary>内容区五元素（淡出/淡入/显隐统一处理；含更新提示条 todo 33）。</summary>
    private UIElement[] ContentElements => _contentElements ??= new UIElement[] { ContentZone, StatsText, InputBox, ButtonsRow, UpdateBanner };

    /// <summary>
    /// 收起态背景顶部过渡色（todo 18）：构造时从 CardBackground.Apply 的 out 参数取得
    /// 本窗口 settings 背景图顶部提取的单色（无背景图/提取失败为 null——渐变兜底可自由
    /// 收缩，不切换）。收起时 CardImageLayer 换成该单色，避免 ImageBrush 随窗口高度收缩
    /// 被垂直挤压变形；展开动画开始时重新 Apply 恢复完整图片。
    /// </summary>
    private SolidColorBrush? _collapsedTopBrush;

    /// <summary>
    /// SummaryWindow 共享单例（托盘与便签共用同一窗口实例）：由 MainWidget.OpenSummary 与
    /// TrayService.OpenSummary 读写；PositionAnchor/SelectedTab 由各调用方设置
    /// （todo 29：不设 Owner，独立顶层窗口，不受本窗口钉底 z 序牵连）。窗口关闭后引用
    /// 保留（IsVisible=false），下次打开时以新实例替换。
    /// </summary>
    public static Window? SharedSummaryWindow { get; set; }

    public MainWidget()
    {
        InitializeComponent();

        _settings = _settingsService.Load();
        // 数据源：设置中心配置的数据库路径（todo 15；null → 默认 %APPDATA% 库）。
        // 自定义路径不可用（目录不可写/文件损坏等）时回退默认库——配置错误绝不能让
        // 应用启动崩溃（设置中心保存前已做可写性校验，此处兜底手改 settings.json 的场景）。
        try
        {
            _store = new EntryStore(_settings.ResolveDbPath());
        }
        catch (Exception)
        {
            _store = new EntryStore(EntryStore.DefaultDbPath());
        }
        _collapsedTitle = string.IsNullOrWhiteSpace(_settings.WidgetTitle)
            ? DefaultWidgetTitle
            : _settings.WidgetTitle.Trim();

        // todo 17 多层背景：底层背景图（裁剪+填充，无图回退主题渐变）+ 中层遮罩
        // （按 CardOpacity），内容层在最上不透明——文字始终可读。
        // todo 18：out 参数顺带取得本窗口背景图的顶部过渡色（收起态单色用）。
        CardBackground.Apply(CardImageLayer, CardShadeLayer, _settings, out _collapsedTopBrush);

        // 锁定按钮初始图标与持久化状态对齐（todo 12：🔓 解锁 / 🔒 锁定）。
        BtnLock.Content = _settings.WindowLocked ? "🔒" : "🔓";

        // 位置：settings 记忆优先（WindowX/WindowY），否则默认停靠主屏工作区右上角。
        if (_settings.WindowX is int savedX && _settings.WindowY is int savedY)
        {
            Left = savedX;
            Top = savedY;
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 12;
            Top = wa.Top + 12;
        }

        // 失焦即钉底：任何普通窗口抢走激活都会把便签压回桌面底层。
        Deactivated += (_, _) => PinToBottom();

        // 30s 兜底定时器：与 2s 健康定时器同一自愈逻辑（todo 29：Deactivated 重钉 +
        // 定时器兜底保持一致——失焦后必然钉底），守卫见 HealZOrderIfNeeded。
        _repinTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _repinTimer.Tick += (_, _) => OnRepinTick();
        _repinTimer.Start();

        // 2s 桌面层健康定时器：Win+D 会把桌面(Progman)抬到 z 序顶部——若此时
        // 便签本就未激活（Deactivated 不会触发），它会卡在桌面层下方被壁纸盖住；
        // 反向异常（远程会话中便签停留在用户点过它的顶层）同样由它自愈。守卫见
        // HealZOrderIfNeeded（真实输入时间戳 + 光标位置，均不会被远程会话卡死）。
        _desktopHealthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _desktopHealthTimer.Tick += (_, _) => OnDesktopHealthTick();
        _desktopHealthTimer.Start();

        // 悬停收起延时定时器（todo 11）：鼠标移出后 0.8s 才收起；触发时再次检查
        // 焦点守卫（正在输入绝不收起），见 OnCollapseTimerTick。
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CollapseDelayMilliseconds) };
        _collapseTimer.Tick += (_, _) => OnCollapseTimerTick();

        // 用户交互时间戳：任何键盘/鼠标输入都会刷新它。健康定时器据此判断
        // "用户正在使用便签"——比 IsActive/IsKeyboardFocusWithin 可靠（远程
        // 会话里这两个信号可能永久卡在 true，导致重钉永远不执行）。
        PreviewKeyDown += (_, _) => _lastInteractionAt = DateTime.UtcNow;
        PreviewMouseLeftButtonDown += (_, _) => _lastInteractionAt = DateTime.UtcNow;
        PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _lastInteractionAt = DateTime.UtcNow;
            }
        };

        // 分辨率/显示器变更时把便签钳回当前工作区内（事件在后台线程触发，
        // 处理器内自行 Dispatcher 转回 UI 线程）。
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>丙烯酸生效状态（程序化判定，供验收分支判断）。</summary>
    public bool IsAcrylicActive => Dwm.IsAcrylicActive;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshAll();   // 先刷新数据再淡入：首屏即真实条数/标题（收起态短标题）
        CacheHeights(); // 双状态高度缓存（展开自然高 + 收起细条高），窗口停靠收起态
        FadeIn();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        bool acrylic = Dwm.TryEnableAcrylic(hwnd);
        if (acrylic)
        {
            // 丙烯酸生效：以深色 tint 叠加替换渐变背景，让模糊桌面透出。
            CardBorder.Background = (System.Windows.Media.Brush)FindResource("AcrylicTintBrush");
            // todo 17：清空多层背景的两层，避免图/渐变盖住丙烯酸模糊。
            CardBackground.ApplyAcrylic(CardImageLayer, CardShadeLayer);
        }

        // 吸附：SourceInitialized 后立即钉底 + 工具窗口样式（不进 Alt+Tab）。
        ZOrder.AddToolWindowStyle(hwnd);
        PinToBottom();

        // 把丙烯酸状态暴露给自动化，供 smoke.ps1 分支断言（uia 报告 HelpText）。
        AutomationProperties.SetHelpText(this, acrylic ? "acrylic:1" : "acrylic:0");
    }

    /// <summary>200ms Opacity 0->1 淡入（窗口 Loaded 后调用）。</summary>
    public void FadeIn()
    {
        Opacity = 0;
        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
        BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>200ms Opacity 1->0 淡出后再 Hide()（todo 5 显隐切换使用）。</summary>
    public void FadeOutAndHide()
    {
        FadeOut(() => Hide());
    }

    /// <summary>200ms Opacity 1->0 淡出后再 Close()。</summary>
    public void FadeOutAndClose()
    {
        FadeOut(() => Close());
    }

    private void FadeOut(Action done)
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
        {
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) => done();
        BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>聚焦输入框（todo 9 热键/单实例唤起的收尾动作）：键盘焦点落到 InputBox。
    /// 用户主动唤起 = 要完整卡片，先强制展开（todo 11）。
    /// todo 19：展开链进行中内容区仍 Collapsed、此刻 Focus() 会落空——标记待聚焦，
    /// 由展开链最终 Completed 在内容区可见后执行（_pendingFocusRequest）。</summary>
    public void FocusInput()
    {
        RequestExpand();   // 用户主动唤起 → 强制展开完整卡片
        if (_animStage == AnimStage.None && ContentZone.Visibility == Visibility.Visible)
        {
            FocusInputNow();
        }
        else
        {
            _pendingFocusRequest = true;
        }
    }

    /// <summary>实际聚焦（幂等）：清待聚焦标记后聚焦输入框。</summary>
    private void FocusInputNow()
    {
        _pendingFocusRequest = false;
        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    // ---- 统计行 / 按钮行 → SummaryWindow（单例复用，与托盘共用 SharedSummaryWindow）----

    private void OnStatsWeekClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenSummary("week");
    }

    private void OnStatsMonthClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenSummary("month");
    }

    private void OnWeekSummaryClick(object sender, RoutedEventArgs e) => OpenSummary("week");

    private void OnMonthSummaryClick(object sender, RoutedEventArgs e) => OpenSummary("month");

    /// <summary>
    /// 打开 SummaryWindow 并选择对应 Tab（窗口实例单例复用，与 TrayService.OpenSummary
    /// 共用 MainWidget.SharedSummaryWindow）。契约：Views.SummaryWindow 为带无参构造的
    /// Window，暴露 public string SelectedTab { get; set; }（"week"/"month"）。
    /// todo 29：不设 Owner 关系（独立顶层窗口，不受本窗口 HWND_BOTTOM 钉底牵连）；
    /// 本窗口仅作级联定位锚点。
    /// </summary>
    private void OpenSummary(string tab)
    {
        var win = SharedSummaryWindow;
        if (win is not { IsVisible: true })
        {
            win = new SummaryWindow();
            SharedSummaryWindow = win;
            if (win is SummaryWindow summary)
            {
                summary.PositionAnchor = this;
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

    /// <summary>
    /// 点击锁定按钮 → 切换 WindowLocked 并持久化（todo 12）。锁定只禁止拖动
    /// （OnHeaderMouseLeftButtonDown 守卫），悬停展开/收起、记录、输入、删除、
    /// 汇总、托盘、热键均不受影响。
    /// </summary>
    private void OnLockClick(object sender, RoutedEventArgs e)
    {
        _settings.WindowLocked = !_settings.WindowLocked;
        BtnLock.Content = _settings.WindowLocked ? "🔒" : "🔓";
        try
        {
            _settingsService.Save(_settings);
        }
        catch
        {
            // 持久化失败不影响本次会话内的锁定状态（下次启动回退默认解锁）。
        }
    }

    /// <summary>标题行按下左键 → 拖动窗口，松手后记忆位置。锁定态完全不启动拖动。</summary>
    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.WindowLocked)
        {
            return;
        }
        try
        {
            DragMove();
            PersistPosition();
        }
        catch (InvalidOperationException)
        {
            // 左键未实际按下（如快速连点导致的重复进入）时 DragMove 抛
            // InvalidOperationException——忽略，不打断任何后续输入。
        }
    }

    /// <summary>把当前 Left/Top 写入 settings.json（WindowX/WindowY），失败静默。</summary>
    private void PersistPosition()
    {
        try
        {
            _settings.WindowX = (int)Left;
            _settings.WindowY = (int)Top;
            _settingsService.Save(_settings);
        }
        catch
        {
            // 设置写入失败不影响便签主功能（下次启动回退默认位）。
        }
    }

    /// <summary>
    /// z 序自愈（todo 29：30s 兜底与 2s 桌面健康定时器共用同一逻辑，与 Deactivated
    /// 重钉保持一致）：便签可见、用户未在便签上活动（10s 无真实输入且光标不在
    /// 窗口内）时，若便签已不在"紧贴桌面层之上"——被壁纸盖住（Win+D 把 Progman
    /// 抬到顶部）或**异常浮在普通窗口之上**（远程会话里 WM_ACTIVATE 交接缺失导致
    /// Deactivated 不触发、便签停留在用户点过它的位置）——就重钉回底。
    /// 焦点守卫 = 真实输入时间戳 + 光标位置（GetCursorPos 是硬件事实，不会被
    /// 远程会话的激活状态卡死）：正在输入/拖动/悬停阅读时绝不动 z 序。
    /// </summary>
    private void HealZOrderIfNeeded()
    {
        if (!IsVisible)
        {
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        if (DateTime.UtcNow - _lastInteractionAt < HealthRepinIdle || ZOrder.IsCursorInside(hwnd))
        {
            return;
        }
        if (!ZOrder.IsDirectlyAboveDesktop(hwnd))
        {
            ZOrder.PinToBottom(hwnd);
        }
    }

    /// <summary>30s 兜底重钉：与 2s 健康定时器同一自愈逻辑（见 HealZOrderIfNeeded）。</summary>
    private void OnRepinTick() => HealZOrderIfNeeded();

    /// <summary>
    /// 2s 桌面层健康检查：桌面层位置在本环境会漂移（Win+D 把它抬到顶部、普通
    /// 窗口激活又把它压回底部）——一旦便签不再是"紧贴桌面层之上"（含被抬顶的
    /// 异常置顶态），就重钉。守卫见 HealZOrderIfNeeded（真实输入 + 光标位置，
    /// 远程会话中不被卡死）。
    /// </summary>
    private void OnDesktopHealthTick() => HealZOrderIfNeeded();

    private void PinToBottom()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ZOrder.PinToBottom(hwnd);
        }
    }

    /// <summary>显示器/分辨率变更：把便签钳回当前主屏工作区内。</summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // SystemEvents 在后台线程触发，钳制必须回到 UI 线程执行。
        Dispatcher.BeginInvoke(ClampToWorkArea);
    }

    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        double x = Left;
        double y = Top;
        if (x < wa.Left)
        {
            x = wa.Left;
        }
        if (x + Width > wa.Right)
        {
            x = wa.Right - Width;
        }
        if (y < wa.Top)
        {
            y = wa.Top;
        }
        if (y + Height > wa.Bottom)
        {
            y = wa.Bottom - Height;
        }
        if (x != Left || y != Top)
        {
            Left = x;
            Top = y;
            PersistPosition();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowDirectClose)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        _allowDirectClose = true;
        FadeOut(() => Close());
    }

    protected override void OnClosed(EventArgs e)
    {
        _repinTimer.Stop();
        _desktopHealthTimer.Stop();
        _collapseTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.OnClosed(e);
    }
}
