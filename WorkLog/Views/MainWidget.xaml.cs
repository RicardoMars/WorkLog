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
/// + 今日记录视图（回车即存、今日列表、空态提示、内联删除确认、统计行与汇总按钮）。
/// </summary>
public partial class MainWidget : Window
{
    private readonly SettingsService _settingsService = new();
    private readonly SettingsData _settings;
    private readonly DispatcherTimer _repinTimer;
    private readonly DispatcherTimer _desktopHealthTimer;
    private readonly EntryStore _store = new();
    private DateTime _lastInteractionAt;
    private bool _allowDirectClose;

    /// <summary>SummaryWindow 单例（todo 7 接线：窗口实例复用，类型经反射防崩占位）。</summary>
    private static Window? _summaryWindow;

    public MainWidget()
    {
        InitializeComponent();

        _settings = _settingsService.Load();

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
        RefreshAll();   // 先刷新数据再淡入：首屏即真实条数/标题，而非 XAML 默认值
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

    /// <summary>聚焦输入框（todo 9 热键/单实例唤起的收尾动作）：键盘焦点落到 InputBox。</summary>
    public void FocusInput()
    {
        InputBox.Focus();
        Keyboard.Focus(InputBox);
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

        bool empty = today.Count == 0;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ListScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        var now = DateTime.Now;
        var week = WeekRange.Get(now);
        var month = MonthRange.Get(now);
        TitleText.Text = $"📋 工作日志 · {now:M月d日} 周{WeekdayCn(now)} · {today.Count} 条";
        StatsTodayRun.Text = $"今日 {today.Count} 条";
        StatsWeekRun.Text = $"本周 {_store.CountRange(week.Start, week.End)} 条";
        StatsMonthRun.Text = $"本月 {_store.CountRange(month.Start, month.End)} 条";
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

    /// <summary>点击 × → 该行内联切换为 删除？[删除][取消]。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            ShowConfirmRow(btn, confirm: true);
        }
    }

    /// <summary>[删除] → DeleteEntry 并刷新（列表重建，确认态自然复位）。</summary>
    private void OnDeleteConfirmClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long id })
        {
            return;
        }
        _store.DeleteEntry(id);
        RefreshAll();
    }

    /// <summary>[取消] → 该行还原为正常态。</summary>
    private void OnDeleteCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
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

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node is not null and not T)
        {
            node = VisualTreeHelper.GetParent(node);
        }
        return node as T;
    }

    // ---- 统计行 / 按钮行 → SummaryWindow（todo 7 接线：占位防崩 + 单例复用）----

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
    /// todo 7 接线：打开 SummaryWindow 并选择对应 Tab（窗口实例单例复用）。
    /// SummaryWindow 尚不存在时仅记录、不崩溃（防崩占位）。
    /// 契约：todo 7 的 Views.SummaryWindow 需为带无参构造的 Window，且暴露
    /// public string SelectedTab { get; set; }（"week"/"month"）。
    /// </summary>
    private void OpenSummary(string tab)
    {
        var type = Type.GetType("WorkLog.Views.SummaryWindow, WorkLog");
        if (type is null)
        {
            System.Diagnostics.Debug.WriteLine($"[worklog] SummaryWindow 未实现（todo 7），忽略 '{tab}' 点击");
            return;
        }
        try
        {
            if (_summaryWindow is not { IsVisible: true } win)
            {
                _summaryWindow = (Window)Activator.CreateInstance(type)!;
                _summaryWindow.Owner = this;
                _summaryWindow.Show();
            }
            else
            {
                win = _summaryWindow;
                if (win.WindowState == WindowState.Minimized)
                {
                    win.WindowState = WindowState.Normal;
                }
                win.Activate();
            }
            type.GetProperty("SelectedTab")?.SetValue(_summaryWindow, tab);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[worklog] OpenSummary 失败：{ex.Message}");
        }
    }

    /// <summary>标题行按下左键 → 拖动窗口，松手后记忆位置。</summary>
    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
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
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.OnClosed(e);
    }
}
