using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using WorkLog.Services;

namespace WorkLog.Views;

/// <summary>
/// 便签卡片窗口：透明无边框圆角半透明卡片 + 200ms 淡入淡出 + 桌面吸附
/// （HWND_BOTTOM 钉底、WS_EX_TOOLWINDOW、焦点守卫定时器、拖动记忆、显示器变更钳制）。
/// </summary>
public partial class MainWidget : Window
{
    private readonly SettingsService _settingsService = new();
    private readonly SettingsData _settings;
    private readonly DispatcherTimer _repinTimer;
    private readonly DispatcherTimer _desktopHealthTimer;
    private DateTime _lastInteractionAt;
    private bool _allowDirectClose;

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
    /// 带与 30s 定时器相同的焦点守卫：绝不在用户输入/拖动中打断。
    /// </summary>
    /// <summary>
    /// 2s 桌面层健康检查：桌面层位置在本环境会漂移（Win+D 把它抬到顶部、普通
    /// 窗口激活又把它压回底部）——一旦便签不再是"紧贴桌面层之上"，就重钉。
    /// 守卫只看 IsActive：便签活跃（用户正在点击/输入/拖动）时绝不动它；
    /// 不活跃时重钉是安全的（用户没有在操作便签）。注意不能用
    /// IsKeyboardFocusWithin——输入框常驻键盘焦点会让重钉永远被跳过。
    /// </summary>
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
