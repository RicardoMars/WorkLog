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

    // ---------------- 悬停展开/收起（todo 11 / todo 19） ----------------
    // 双状态固定高度 + Height DoubleAnimation：SizeToContent=Height 与高度动画冲突，
    // 故窗口为 Manual，展开/收起高度分别在 OnLoaded/RefreshAll 后以"临时 SizeToContent=Height
    // 测 ActualHeight"方式缓存。
    // todo 19 两阶段抽屉动画：收起 = 内容区 60ms 淡出 → 折叠 → 高度动画（期间仅标题行+
    // 背景布局，成本极低）；展开 = 高度动画（内容仍 Collapsed）→ 内容区一次性布局 +
    // 60ms 淡入。淡出/淡入/高度动画全程临时移除投影（DropShadowEffect 软件渲染最贵），
    // 链完成/取消时恢复。链被中断（展开中再收起/收起中再展开）由代际令牌保证最终态一致。
    // 键盘焦点在窗口内（正在输入）时绝不收起。

    /// <summary>鼠标移入窗口 → 立即展开（取消待收起的延时）。</summary>
    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        RequestExpand();
    }

    /// <summary>鼠标移出窗口 → 武装 0.8s 收起定时器（焦点守卫：正在输入不武装）。
    /// 守卫只看输入框：窗口因启动/唤起被激活而持有键盘焦点（焦点在窗口根/ScrollViewer）
    /// 不算"正在输入"，鼠标移出照常收起。todo 15：自动收缩开关关闭时永不武装。</summary>
    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_settings.AutoCollapse)
        {
            _collapseTimer.Stop();
            return;
        }
        // 启动前检查：正在输入（输入框有内容）时，即使鼠标移出也不启动收起。
        // todo 28：守卫从"输入框持有键盘焦点"改为"输入框文本非空"——回车保存后
        // 输入框已清空，用户移开鼠标即可正常收起（焦点在输入框内不等于正在输入）。
        if (!string.IsNullOrWhiteSpace(InputBox.Text))
        {
            _collapseTimer.Stop();
            return;
        }
        _collapseTimer.Stop();
        _collapseTimer.Start();
    }

    /// <summary>0.8s 延时到 → 再查一次焦点守卫后收起（期间鼠标移回则已被取消）。</summary>
    private void OnCollapseTimerTick()
    {
        _collapseTimer.Stop();
        // 触发时再检查一次：延时期间用户可能已重新开始输入（输入框有内容 = 正在输入）。
        // todo 28：守卫改为文本非空，回车保存后输入框已清空 → 允许收起。
        if (!_settings.AutoCollapse || !string.IsNullOrWhiteSpace(InputBox.Text) || !IsVisible)
        {
            return;
        }
        Collapse();
    }

    /// <summary>用户主动唤起（热键/单实例，经 FocusInput）→ 取消待收起并强制展开。</summary>
    private void RequestExpand()
    {
        _collapseTimer.Stop();
        Expand();
    }

    /// <summary>
    /// 展开（todo 19 两阶段抽屉动画）：阶段 1 先动画窗口高度到展开自然高——内容区保持
    /// Collapsed，高度动画期间窗口内仅标题行+背景层参与布局，成本极低（不再逐帧重排
    /// 列表/统计/输入框/按钮）；阶段 2 高度到位后内容区一次性布局 + 60ms 淡入，再恢复
    /// 滚动条与投影。全程临时移除投影（DropShadowEffect 在分层窗口=软件渲染下逐帧重算
    /// 最贵），链完成/取消时恢复。被打断（收起中重进、收起中热键唤起）时由代际令牌
    /// 保证旧链收尾不执行、新链从稳定中间态接管。
    /// </summary>
    private void Expand()
    {
        if (!IsLoaded || _isExpanded)
        {
            return;
        }
        CancelCurrentAnimation();   // 打断进行中的链（收起淡出/高度动画等），复位到稳定中间态
        _isExpanded = true;
        _animStage = AnimStage.ExpandHeight;
        int token = _animToken;     // 本链令牌（CancelCurrentAnimation 已自增，对本链唯一）
        // 阶段 1 前置：内容区必须折叠（打断收起淡出时内容仍可见——折叠后高度动画期间
        // 只剩标题行+背景，绝无压缩重排）。
        SetContentVisibility(false);
        // todo 18：展开链开始时恢复完整图片/渐变 + 遮罩（Apply 重设各层透明度并输出
        // 顶部色），动画全程要么纯单色要么纯图片，绝不出现挤压变形的中间态。
        // 丙烯酸分支（分层已清空、由 DWM 模糊承载）不参与。
        if (!Dwm.IsAcrylicActive)
        {
            CardBackground.Apply(CardImageLayer, CardShadeLayer, _settings, out _collapsedTopBrush);
        }
        HideScrollBarsForAnimation();   // 动画期间不弹滚动条（todo 11 follow-up）
        RemoveShadow();                 // 高度动画全程无投影（最贵的逐帧重算）
        if (_expandedHeight <= 0)
        {
            CacheExpandedHeight();
        }

        // 阶段 1：高度动画到展开自然高（内容仍 Collapsed，仅标题行+背景布局）。
        var heightAnim = new DoubleAnimation(_expandedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        heightAnim.Completed += (_, _) =>
        {
            if (token != _animToken)
            {
                return;   // 链已被打断：收尾由新链负责
            }
            // 阶段 2：内容区一次性布局 + 60ms 淡入。
            _animStage = AnimStage.ExpandFadeIn;
            SetContentVisibility(true);
            // todo 33：收起态收到的更新提示，此刻内容与提示条已可见——重测含提示条的
            // 展开高度并应用（否则提示条会把底行内容挤出窗口）。
            if (_bannerHeightPending)
            {
                _bannerHeightPending = false;
                CacheExpandedHeight();
            }
            TitleText.Text = _fullTitle;
            AnimateContentOpacity(0, 1, ContentFadeMilliseconds, () =>
            {
                if (token != _animToken)
                {
                    return;
                }
                _animStage = AnimStage.None;
                ResetContentOpacity();
                RestoreScrollBars();
                RestoreShadow();
                if (_pendingFocusRequest)
                {
                    _pendingFocusRequest = false;
                    FocusInputNow();
                }
            });
        };
        BeginAnimation(HeightProperty, heightAnim);
    }

    /// <summary>
    /// 收起（todo 19 两阶段抽屉动画）：阶段 1 内容区 60ms 淡出（纯 Opacity 动画，无任何
    /// 重排）→ 阶段 2 折叠内容区（Collapsed，彻底退出布局）后再动画窗口高度到标题行——
    /// 高度动画期间仅标题行+背景层布局，成本极低 → 完成后标题切回收起态并恢复投影。
    /// 被打断（鼠标移回 RequestExpand / 热键唤起）时新链接管，最终态保证一致。
    /// todo 15：自动收缩开关关闭时永不收起（常驻展开）。
    /// </summary>
    private void Collapse()
    {
        if (!_isExpanded || !_settings.AutoCollapse)
        {
            return;
        }
        CancelCurrentAnimation();   // 打断进行中的链（展开高度动画/淡入等），复位到稳定中间态
        _isExpanded = false;
        _pendingFocusRequest = false;   // 收起链不会聚焦：作废任何待聚焦请求
        int token = _animToken;
        // todo 18：收起链开始时把背景切为图片顶部提取的单一过渡色（SolidColorBrush，
        // 随高度收缩无任何挤压变形）；无背景图（渐变可自由收缩）或丙烯酸生效时不切换。
        // 单色同样经 CardShadeLayer 遮罩（CardOpacity 语义不变），收起态标题文字可读。
        if (!Dwm.IsAcrylicActive && _collapsedTopBrush != null)
        {
            CardImageLayer.Background = _collapsedTopBrush;
        }
        HideScrollBarsForAnimation();
        RemoveShadow();

        if (ContentZone.Visibility == Visibility.Visible)
        {
            // 阶段 1：内容区 60ms 淡出（纯 Opacity，无重排）。
            _animStage = AnimStage.CollapseFadeOut;
            AnimateContentOpacity(1, 0, ContentFadeMilliseconds, () =>
            {
                if (token != _animToken)
                {
                    return;
                }
                CollapseContentAndShrink(token);
            });
        }
        else
        {
            // 内容已折叠（打断展开链的高度动画阶段时）→ 跳过淡出直接进入高度动画。
            CollapseContentAndShrink(token);
        }
    }

    /// <summary>收起链阶段 2：折叠内容区后动画窗口高度到收起高；完成后收尾（标题/投影）。</summary>
    private void CollapseContentAndShrink(int token)
    {
        _animStage = AnimStage.CollapseHeight;
        SetContentVisibility(false);
        ResetContentOpacity();   // 折叠后透明度复位为 1，下次展开链淡入从 0 重新开始
        var anim = new DoubleAnimation(_collapsedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        anim.Completed += (_, _) =>
        {
            if (token != _animToken)
            {
                return;
            }
            _animStage = AnimStage.None;
            TitleText.Text = _collapsedTitle;
            RestoreShadow();
        };
        BeginAnimation(HeightProperty, anim);
    }

    /// <summary>
    /// 取消进行中的动画链（todo 19）：自增代际令牌（使旧链所有已排队/待执行的 Completed
    /// 收尾失效）、停掉高度与内容透明度动画、内容透明度复位为 1（链取消后内容若可见立即
    /// 回到不透明，绝不半透明悬空）、恢复投影。不触碰 _isExpanded——由发起新链的
    /// Expand/Collapse 各自设置目标态。
    /// </summary>
    private void CancelCurrentAnimation()
    {
        _animToken++;
        _animStage = AnimStage.None;
        BeginAnimation(HeightProperty, null);
        ResetContentOpacity();
        RestoreShadow();
    }

    /// <summary>动画期间临时移除卡片投影（todo 19）：软件渲染下 24px DropShadowEffect
    /// 逐帧重算是全树最贵的部分，淡出/淡入/高度动画全程不渲染它。</summary>
    private void RemoveShadow()
    {
        if (_shadowRemoved)
        {
            return;
        }
        _shadowRemoved = true;
        CardBorder.Effect = null;
    }

    /// <summary>动画链结束/取消后恢复投影（幂等：仅当移除过才恢复一次）。</summary>
    private void RestoreShadow()
    {
        if (!_shadowRemoved)
        {
            return;
        }
        _shadowRemoved = false;
        CardBorder.Effect = (System.Windows.Media.Effects.Effect)FindResource("CardShadowEffect");
    }

    /// <summary>内容区四元素统一透明度动画（todo 19）：各自 BeginAnimation，全部 Completed
    /// 后调用回调（任一中途被取消则回调不触发——由调用方代际令牌兜底）。</summary>
    private void AnimateContentOpacity(double from, double to, double milliseconds, Action? completed)
    {
        int remaining = ContentElements.Length;
        foreach (var element in ContentElements)
        {
            var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds));
            anim.Completed += (_, _) =>
            {
                remaining--;
                if (remaining == 0)
                {
                    completed?.Invoke();
                }
            };
            element.BeginAnimation(UIElement.OpacityProperty, anim);
        }
    }

    /// <summary>清除内容区透明度动画并复位为 1（折叠后/链取消后调用，展开淡入从头开始）。</summary>
    private void ResetContentOpacity()
    {
        foreach (var element in ContentElements)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        }
    }

    /// <summary>
    /// 展开/收起动画期间隐藏所有滚动条（外层 CardScroll + 内部 ListScroll）：动画中途窗口
    /// 高度小于内容自然高时 Auto 会弹出原生滚动条、动画结束才消失（todo 11 follow-up 缺陷）。
    /// Hidden 下滚轮仍可滚动（ScrollViewer 仅隐藏条，不禁止滚动）。
    /// </summary>
    private void HideScrollBarsForAnimation()
    {
        CardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        ListScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
    }

    /// <summary>展开动画完成后恢复 Auto：外层仅内容超高时出条，内部今日列表滚动提示回归。</summary>
    private void RestoreScrollBars()
    {
        CardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        ListScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
    }

    /// <summary>内容区（列表/统计/输入框/按钮行）显隐；标题行始终保留（收起态拖动区）。
    /// 更新提示条（todo 33）单独按 _bannerShown 门控：仅检测到新版后随内容展开可见，
    /// 无新版保持 Collapsed（不占空间、不影响展开高度缓存）。</summary>
    private void SetContentVisibility(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        ContentZone.Visibility = v;
        StatsText.Visibility = v;
        InputBox.Visibility = v;
        ButtonsRow.Visibility = v;
        UpdateBanner.Visibility = visible && _bannerShown ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 更新提示条（todo 33 可靠性A） ----------------

    /// <summary>
    /// 显示非侵入更新提示条：标题行下方细提示条"✨ 发现新版本 vX.Y.Z · 点击下载"，点击用
    /// 系统默认浏览器打开 GitHub Releases 页。由 App 后台更新检查完成后经 Dispatcher 调用；
    /// 无新版/网络失败时从不调用。当前收起态则标记待显示——下一轮展开自动可见（含高度重测）。
    /// </summary>
    public void ShowUpdateBanner(string? latestVersion, string? releaseUrl)
    {
        if (_bannerShown)
        {
            return;   // 只显示一次（单次会话内重复检查不重复提示）
        }
        _bannerShown = true;
        _updateReleaseUrl = string.IsNullOrWhiteSpace(releaseUrl) ? DefaultUpdateReleaseUrl : releaseUrl;
        ShowBanner($"✨ 发现新版本 {latestVersion ?? ""} · 点击下载");
    }

    /// <summary>
    /// 数据库损坏提示（todo 35 可靠性C）：启动时 DbIntegrity 检测到坏库并已备份重建后，
    /// 由 App 经 Dispatcher 调用。复用更新提示条元素（与更新提示互斥显示，损坏提示优先
    /// ——更严重的信息先到先占位）；不可点击（无跳转目标）。收起态同样标记待显示。
    /// </summary>
    public void ShowCorruptionNotice()
    {
        _bannerShown = true;                       // 占住提示条（更新提示不再显示）
        _updateReleaseUrl = "";                    // 损坏提示无跳转目标：点击无操作
        ShowBanner($"⚠ {DbIntegrity.CorruptionMessage}");
    }

    /// <summary>
    /// 提示条显示公共路径：内容可见且无动画 → 直接显示并重测高度；展开动画进行中 →
    /// 立即显示 + 标记链阶段 2 重测；收起态 → 仅标记待显示（下一轮展开自动可见）。
    /// </summary>
    private void ShowBanner(string text)
    {
        UpdateBanner.Content = text;
        if (_isExpanded && _animStage == AnimStage.None)
        {
            UpdateBanner.Visibility = Visibility.Visible;
            CacheExpandedHeight();   // 重测含提示条的自然高并应用（防内容被滚动裁切）
        }
        else if (_isExpanded)
        {
            // 展开动画进行中：先显示，高度由链阶段 2 的 _bannerHeightPending 路径重测收尾。
            UpdateBanner.Visibility = Visibility.Visible;
            _bannerHeightPending = true;
        }
        else
        {
            // 收起态：提示条随内容折叠隐藏（SetContentVisibility 按 _bannerShown 恢复），
            // 展开高度留给下一轮展开链阶段 2 重测。
            _bannerHeightPending = true;
        }
    }

    /// <summary>点击更新提示条 → 系统默认浏览器打开 GitHub Releases 页（失败静默）；
    /// 损坏提示（_updateReleaseUrl 为空）点击无操作。</summary>
    private void OnUpdateBannerClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_updateReleaseUrl))
        {
            return;   // 损坏提示条不可点击
        }
        try
        {
            Process.Start(new ProcessStartInfo(_updateReleaseUrl) { UseShellExecute = true });
        }
        catch
        {
            // 打开浏览器失败（无默认浏览器/策略限制）：提示条已足够非侵入，静默即可。
        }
    }

    /// <summary>
    /// 双状态高度缓存（OnLoaded 后调用）：临时 SizeToContent=Height 分别测内容自然高
    /// （展开态）与仅标题行高（收起态），再恢复 Manual 并停靠收起态。
    /// </summary>
    private void CacheHeights()
    {
        SetContentVisibility(true);
        SizeToContent = SizeToContent.Height;
        UpdateLayout();
        _expandedHeight = ActualHeight;

        SetContentVisibility(false);
        UpdateLayout();
        _collapsedHeight = ActualHeight;

        SizeToContent = SizeToContent.Manual;
        Height = _collapsedHeight;
        _isExpanded = false;
        TitleText.Text = _collapsedTitle;
        // todo 18：启动即停靠收起态——背景同步切为顶部过渡色，避免启动瞬间窗口以收起
        // 高度显示被挤压的背景图（与 Collapse() 同一语义；无背景图/丙烯酸时不切换）。
        if (!Dwm.IsAcrylicActive && _collapsedTopBrush != null)
        {
            CardImageLayer.Background = _collapsedTopBrush;
        }
        // todo 15：自动收缩开关关闭 → 启动即常驻展开。
        if (!_settings.AutoCollapse)
        {
            Expand();
        }
    }

    /// <summary>
    /// 刷新展开高度缓存（内容变化后）：重新测自然高并直接应用（窗口已展开，无跳变）；
    /// 先停掉进行中的高度动画，避免动画值与新测量值互相覆盖。
    /// </summary>
    private void CacheExpandedHeight()
    {
        if (!IsLoaded || !IsVisible || !_isExpanded)
        {
            return;
        }
        BeginAnimation(HeightProperty, null);
        SizeToContent = SizeToContent.Height;
        UpdateLayout();
        _expandedHeight = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        Height = _expandedHeight;
    }

    // ---------------- 今日记录视图（todo 6） ----------------

    /// <summary>回车即存：trim 后非空才写入 → 清空输入框 → 120ms 缩放反馈 → 刷新列表与统计 → 保持焦点。</summary>
    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }
        e.Handled = true;
        var text = InputBox.Text.Trim();
        if (text.Length == 0)
        {
            return;   // 空内容（含纯空白）回车不保存、无任何操作
        }
        _store.AddEntry(text);
        InputBox.Clear();
        AnimateSaveFeedback();
        RefreshAll();
        FocusInput();   // 保持焦点以支持连续记录
    }

    /// <summary>120ms 缩放反馈：卡片 ScaleTransform 1 → 0.97 → 1（保存成功的轻量动效）。</summary>
    private void AnimateSaveFeedback()
    {
        var scale = new ScaleTransform(1, 1, CardBorder.ActualWidth / 2, CardBorder.ActualHeight / 2);
        CardBorder.RenderTransform = scale;
        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(120),
        };
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.97, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    /// <summary>刷新今日列表/空态/标题/统计——全部经 EntryStore 查询，不做内存缓存以保一致。</summary>
    private void RefreshAll()
    {
        var today = _store.GetToday();
        TodayList.ItemsSource = today;

        // 删光全部 → 不可能再有行处于确认态，清空集合（todo 13 边界：无幽灵确认态残留）。
        if (today.Count == 0)
        {
            _confirmingIds.Clear();
        }
        // ItemsSource 重建会丢弃所有行容器的内联确认态，这里按 Id 恢复（todo 13）。
        RestoreConfirmStates();

        bool empty = today.Count == 0;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ListScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        var now = DateTime.Now;
        var week = WeekRange.Get(now);
        var month = MonthRange.Get(now);
        // 完整标题只在展开态显示；收起态保持短标题（todo 11）。
        // todo 15：标题前缀取自定义标题（默认 📋 工作日志）。
        _fullTitle = $"{_collapsedTitle} · {now:M月d日} 周{WeekdayCn(now)} · {today.Count} 条";
        TitleText.Text = _isExpanded ? _fullTitle : _collapsedTitle;
        StatsTodayRun.Text = $"今日 {today.Count} 条";
        StatsWeekRun.Text = $"本周 {_store.CountRange(week.Start, week.End)} 条";
        StatsMonthRun.Text = $"本月 {_store.CountRange(month.Start, month.End)} 条";

        // 内容变化（新增/删除）后重测展开高度并应用（仅展开态：收起态无内容变化入口）。
        if (_isExpanded)
        {
            CacheExpandedHeight();
        }
    }

    private static string WeekdayCn(DateTime d) => "日一二三四五六日"[(int)d.DayOfWeek].ToString();

    // ---- 删除（行内联确认：删除？[删除][取消]，不弹原生 MessageBox）----

    /// <summary>行悬停 → 显示 ×（× 常驻可视树，仅透明度由 hover 控制）。</summary>
    private void OnRowMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border row && row.FindName("DeleteButton") is Button del)
        {
            del.Opacity = 1;
        }
    }

    /// <summary>行离开 → 隐藏 ×。</summary>
    private void OnRowMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border row && row.FindName("DeleteButton") is Button del)
        {
            del.Opacity = 0;
        }
    }

    /// <summary>点击 × → 该行内联切换为 删除？[删除][取消]，并登记到确认态集合（todo 13）。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } btn)
        {
            _confirmingIds.Add(id);
            ShowConfirmRow(btn, confirm: true);
        }
    }

    /// <summary>[删除] → 从确认态集合移除该行后 DeleteEntry 并刷新（列表重建后
    /// RefreshAll → RestoreConfirmStates 恢复其他行的确认态，todo 13）。</summary>
    private void OnDeleteConfirmClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long id })
        {
            return;
        }
        _confirmingIds.Remove(id);
        _store.DeleteEntry(id);
        RefreshAll();
    }

    /// <summary>[取消] → 该行还原为正常态，并从确认态集合移除（todo 13）。</summary>
    private void OnDeleteCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } btn)
        {
            _confirmingIds.Remove(id);
            ShowConfirmRow(btn, confirm: false);
        }
    }

    /// <summary>切换某行的"正常 / 删除？[删除][取消]"两态（DataTemplate 内按模板 namescope 查找）。</summary>
    private static void ShowConfirmRow(Button anchor, bool confirm)
    {
        if (FindAncestor<Border>(anchor) is not { } row)
        {
            return;
        }
        if (row.FindName("NormalContent") is UIElement normal)
        {
            normal.Visibility = confirm ? Visibility.Collapsed : Visibility.Visible;
        }
        if (row.FindName("DeleteButton") is Button del)
        {
            del.Visibility = confirm ? Visibility.Collapsed : Visibility.Visible;
            if (!confirm)
            {
                del.Opacity = 1;   // 取消时鼠标仍在行上，直接恢复可见
            }
        }
        if (row.FindName("ConfirmContent") is UIElement confirmPanel)
        {
            confirmPanel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 重建列表后恢复仍在删除确认态的行（todo 13）：ItemsSource 重建会让所有行容器
    /// 丢失内联确认态，此处按 Id 在 _confirmingIds 中找出仍存在的行并重新 ShowConfirmRow(true)。
    /// ItemsControl 默认 StackPanel 面板无虚拟化，UpdateLayout 后容器必已生成；仍加一次
    /// Loaded 优先级兜底重试（防极端时序下容器未就绪），重试仅排队一次避免无限循环。
    /// </summary>
    private void RestoreConfirmStates()
    {
        if (_confirmingIds.Count == 0)
        {
            return;
        }
        TodayList.UpdateLayout();
        bool pending = false;
        foreach (var entry in TodayList.Items.OfType<Entry>())
        {
            if (!_confirmingIds.Contains(entry.Id))
            {
                continue;
            }
            if (TodayList.ItemContainerGenerator.ContainerFromItem(entry) is not { } container
                || FindVisualChild<Border>(container) is not { } row
                || row.FindName("DeleteButton") is not Button btn)
            {
                pending = true;   // 容器尚未生成：兜底重试
                continue;
            }
            ShowConfirmRow(btn, confirm: true);
        }
        if (pending && !_restoreRetryScheduled)
        {
            _restoreRetryScheduled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _restoreRetryScheduled = false;
                RestoreConfirmStates();
            });
        }
    }

    /// <summary>深度优先查找可视子树中第一个 T（容器 → DataTemplate 根 RowRoot Border）。</summary>
    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }
            if (FindVisualChild<T>(child) is { } deeper)
            {
                return deeper;
            }
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node is not null and not T)
        {
            node = VisualTreeHelper.GetParent(node);
        }
        return node as T;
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
