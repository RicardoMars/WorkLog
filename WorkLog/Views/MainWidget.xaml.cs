using System.ComponentModel;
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
    /// <summary>鼠标移出后到收起的延时（ms）。</summary>
    private const double CollapseDelayMilliseconds = 800;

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

    // ---- 展开/收起双状态（todo 11）----
    private double _expandedHeight;      // 展开态窗口高度（内容自然高，RefreshAll/OnLoaded 后缓存）
    private double _collapsedHeight;     // 收起态窗口高度（标题行 + 上下 32px 投影空间）
    private bool _isExpanded;            // 当前是否展开（收起动画 Completed 后内容区才折叠）
    private string _fullTitle = DefaultWidgetTitle;   // 展开态完整标题（📋 工作日志 · M月d日 周X · N 条）

    /// <summary>
    /// 收起态背景顶部过渡色（todo 18）：构造时从 CardBackground.Apply 的 out 参数取得
    /// 本窗口 settings 背景图顶部提取的单色（无背景图/提取失败为 null——渐变兜底可自由
    /// 收缩，不切换）。收起时 CardImageLayer 换成该单色，避免 ImageBrush 随窗口高度收缩
    /// 被垂直挤压变形；展开动画开始时重新 Apply 恢复完整图片。
    /// </summary>
    private SolidColorBrush? _collapsedTopBrush;

    /// <summary>
    /// SummaryWindow 共享单例（托盘与便签共用同一窗口实例）：由 MainWidget.OpenSummary 与
    /// TrayService.OpenSummary 读写；Owner/SelectedTab 由各调用方设置。窗口关闭后引用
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

        // 30s 兜底定时器：仅在窗口无键盘焦点且不活跃时钉底（焦点守卫，
        // 绝不在用户输入中打断——见 OnRepinTick 的守卫条件）。
        _repinTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _repinTimer.Tick += (_, _) => OnRepinTick();
        _repinTimer.Start();

        // 2s 桌面层健康定时器：Win+D 会把桌面(Progman)抬到 z 序顶部——若此时
        // 便签本就未激活（Deactivated 不会触发），它会卡在桌面层下方被壁纸盖住。
        // 该定时器只做廉价检查（便签是否位于桌面层之下），且带与 30s 定时器相同
        // 的焦点守卫，仅在便签不可见且无用户输入时自愈重钉。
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
    /// 用户主动唤起 = 要完整卡片，先强制展开（todo 11）。</summary>
    public void FocusInput()
    {
        RequestExpand();   // 用户主动唤起 → 强制展开完整卡片
        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    // ---------------- 悬停展开/收起（todo 11） ----------------
    // 双状态固定高度 + Height DoubleAnimation：SizeToContent=Height 与高度动画冲突，
    // 故窗口为 Manual，展开/收起高度分别在 OnLoaded/RefreshAll 后以"临时 SizeToContent=Height
    // 测 ActualHeight"方式缓存；收起动画 Completed 后才折叠内容区（动画期间内容保持可见，
    // 避免压缩变形/闪烁）；键盘焦点在窗口内（正在输入）时绝不收起。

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
        // 启动前检查：正在输入（键盘焦点在输入框内）时，即使鼠标移出也不启动收起。
        if (InputBox.IsKeyboardFocusWithin)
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
        // 触发时再检查一次：延时期间用户可能已把键盘焦点切回输入框（如键盘导航）。
        if (!_settings.AutoCollapse || InputBox.IsKeyboardFocusWithin || !IsVisible)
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

    /// <summary>展开：内容区先恢复可见，再动画高度到展开自然高（150ms 快速）。</summary>
    private void Expand()
    {
        if (!IsLoaded || _isExpanded)
        {
            return;
        }
        _isExpanded = true;
        // todo 18：展开动画开始时恢复完整图片/渐变 + 遮罩（Apply 重设各层透明度与
        // out 顶部色），动画全程要么纯单色要么纯图片，绝不出现挤压变形的中间态。
        // 丙烯酸分支（分层已清空、由 DWM 模糊承载）不参与。
        if (!Dwm.IsAcrylicActive)
        {
            CardBackground.Apply(CardImageLayer, CardShadeLayer, _settings, out _collapsedTopBrush);
        }
        HideScrollBarsForAnimation();   // 动画期间不弹滚动条（todo 11 follow-up）
        SetContentVisibility(true);
        TitleText.Text = _fullTitle;
        if (_expandedHeight <= 0)
        {
            CacheExpandedHeight();
        }
        var anim = new DoubleAnimation(_expandedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            // 展开动画完成（未被收起打断）→ 恢复 Auto：外层仅超高时出条，内部列表滚动提示回归。
            if (_isExpanded)
            {
                RestoreScrollBars();
            }
        };
        BeginAnimation(HeightProperty, anim);
    }

    /// <summary>
    /// 收起：动画高度到细标题条高；Completed 后才把内容区折叠（否则动画中内容被压缩变形）。
    /// 动画期间鼠标移回（Expand 重开）时动画被替换、Completed 不触发，内容保持可见。
    /// todo 15：自动收缩开关关闭时永不收起（常驻展开）。
    /// </summary>
    private void Collapse()
    {
        if (!_isExpanded || !_settings.AutoCollapse)
        {
            return;
        }
        _isExpanded = false;
        // todo 18：收起动画开始时把背景切为图片顶部提取的单一过渡色（SolidColorBrush，
        // 随高度收缩无任何挤压变形）；无背景图（渐变可自由收缩）或丙烯酸生效时不切换。
        // 单色同样经 CardShadeLayer 遮罩（CardOpacity 语义不变），收起态标题文字可读。
        if (!Dwm.IsAcrylicActive && _collapsedTopBrush != null)
        {
            CardImageLayer.Background = _collapsedTopBrush;
        }
        HideScrollBarsForAnimation();   // 收起动画期间内容区尚未折叠，列表也会弹滚动条（todo 11 follow-up）
        var anim = new DoubleAnimation(_collapsedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        anim.Completed += (_, _) =>
        {
            if (!_isExpanded)
            {
                SetContentVisibility(false);
                TitleText.Text = _collapsedTitle;
            }
        };
        BeginAnimation(HeightProperty, anim);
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

    /// <summary>内容区（列表/统计/输入框/按钮行）显隐；标题行始终保留（收起态拖动区）。</summary>
    private void SetContentVisibility(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        ContentZone.Visibility = v;
        StatsText.Visibility = v;
        InputBox.Visibility = v;
        ButtonsRow.Visibility = v;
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
    /// </summary>
    private void OpenSummary(string tab)
    {
        var win = SharedSummaryWindow;
        if (win is not { IsVisible: true })
        {
            win = new SummaryWindow();
            SharedSummaryWindow = win;
            win.Owner = this;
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
        if (win is SummaryWindow summary)
        {
            summary.SelectedTab = tab;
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

    /// <summary>30s 兜底重钉：仅在窗口可见、无键盘焦点且不活跃时钉底。</summary>
    private void OnRepinTick()
    {
        if (IsVisible && !IsKeyboardFocusWithin && !IsActive)
        {
            PinToBottom();
        }
    }

    /// <summary>
    /// 2s 桌面层健康检查：桌面层位置在本环境会漂移（Win+D 把它抬到顶部、普通
    /// 窗口激活又把它压回底部）——一旦便签不再是"紧贴桌面层之上"，就重钉。
    /// 焦点守卫 = 用户交互窗口（60s 内有过键盘/鼠标输入视为正在使用便签，
    /// 绝不在用户输入/拖动中打断）；IsActive/IsKeyboardFocusWithin 在远程会话
    /// 中可能永久为 true 导致重钉失效，故不用它们做守卫。
    /// </summary>
    private void OnDesktopHealthTick()
    {
        if (!IsVisible || DateTime.UtcNow - _lastInteractionAt < TimeSpan.FromSeconds(60))
        {
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && !ZOrder.IsDirectlyAboveDesktop(hwnd))
        {
            ZOrder.PinToBottom(hwnd);
        }
    }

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
