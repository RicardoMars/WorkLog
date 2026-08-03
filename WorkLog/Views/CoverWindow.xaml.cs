using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WorkLog.Services;
// WPF + WinForms 双启用：以下类型与 WinForms 同名，按项目约定用 using 别名消歧。
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using Cursors = System.Windows.Input.Cursors;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace WorkLog.Views;

/// <summary>
/// Cover 背景设置独立子窗口（todo 30 重构，仿 QQ 聊天背景）：普通标准窗口。
/// 预览 = 完整图片 + 取景框叠加（QQ 交互）：
///   · 图片层整张等比显示在预览舞台上（不裁剪——超出取景框的图片部分仍可见，仅被舞台裁剪）；
///   · 中间叠加模拟便签卡的取景框（规范 274×438），框内 = 保存后便签实际显示区域；
///   · 拖动**图片**（取景框不动）平移；滚轮以取景框中心为锚缩放；
///   · 框外压暗遮罩让框内醒目（框外图片仍可见）。
/// 坐标映射与 CardBackground.UpdateCoverViewbox 共用同一数学（offset/zoom 归一化定义
/// 与便签规范卡片常量）→ 预览所见 = 保存后便签展开态实际渲染（所见即所得，消除偏差）。
/// </summary>
public partial class CoverWindow : Window
{
    /// <summary>缩放上限（UI 钳制；SettingsService.Load 只保下限 ≥1）。</summary>
    private const double CoverMaxZoom = 10;
    /// <summary>滚轮缩放步进：每次 ±10%。</summary>
    private const double CoverWheelStep = 1.1;

    /// <summary>
    /// 便签卡片取景框规范尺寸（与 MainWidget 展开态实际卡片一致）：
    /// 宽 = 窗口 340 − 2×32 投影边距 − 2×1 描边 = 274；
    /// 高 = 展开态窗口自然高 462（15 条内容列表封顶 220 + 标题/统计/输入/按钮/边距）
    ///     − 64 投影边距 − 2 描边 = 396。
    /// CardBackground.UpdateCoverViewbox 按元素实际尺寸 (274×396) 算取景框——预览与渲染
    /// 共用同一常量与公式 ⇒ 同一 offset/zoom 下显示的图片区域逐像素一致（所见即所得）。
    /// </summary>
    private const double CardW = 274;
    private const double CardH = 396;

    /// <summary>单例复用（与 SettingsWindow 同一模式）。</summary>
    private static CoverWindow? _instance;

    private readonly SettingsService _settingsService;
    private readonly SettingsData _data;
    /// <summary>仅用于级联定位的锚窗口（todo 29）：不设 Owner 关系，定位仍以设置窗口为基准。</summary>
    private readonly Window? _anchor;
    private BitmapImage? _bitmap;              // 预览图（null = 无图，预览区留空）
    private DispatcherTimer? _toastTimer;

    // ---- 交互状态（舞台坐标）----
    private bool _panning;                     // 正在拖动图片平移
    private Point _dragStart;                  // 拖拽起点（舞台坐标）
    private double _startOffsetX;              // 拖拽起始平移（归一化）
    private double _startOffsetY;

    private CoverWindow(SettingsData data, SettingsService service, Window? anchor)
    {
        InitializeComponent();
        _data = data;
        _settingsService = service;
        _anchor = anchor;
        _bitmap = CardBackground.TryLoadImage(_data.BackgroundImagePath ?? string.Empty);
        // 显式同步滑块与百分比文本：若配置值恰为 Minimum，ValueChanged 不触发。
        CoverOpacitySlider.Value = Math.Clamp(_data.CardOpacity * 100, CoverOpacitySlider.Minimum, CoverOpacitySlider.Maximum);
        CoverOpacityValue.Text = $"{CoverOpacitySlider.Value:F0}%";
        RenderPreview();
    }

    /// <summary>
    /// 打开 CoverWindow（单例）：**不设 Owner 关系**（todo 29——独立顶层窗口，
    /// 不再随设置/主窗口的 HWND_BOTTOM 钉底被压底）；anchor 仅用于级联定位
    /// （打开位置 = 设置窗口 + Step*_active，WindowStartupLocation=Manual）。
    /// 复用设置窗口的 SettingsData 草稿——用户在设置窗口改了图/透明度但未保存时，
    /// 预览反映的正是用户将要保存的内容。
    /// </summary>
    public static void Open(Window anchor, SettingsData data, SettingsService service)
    {
        if (_instance is { IsVisible: true })
        {
            _instance.Activate();
            return;
        }
        _instance = new CoverWindow(data, service, anchor);
        _instance.Show();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 布局完成后重放预览（构造期 ActualWidth=0，取景框摆放会跳过）。
        RenderPreview();
        // todo 26：打开即到前台（普通窗口标准行为，非置顶）——TitleBarTheme 内部
        // 用 AttachThreadInput 兼容 Windows 前台锁。
        TitleBarTheme.ActivateToForeground(this);
    }

    /// <summary>窗口可缩放（ResizeMode=CanResize）：舞台尺寸变化时重放预览。</summary>
    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e) => RenderPreview();

    /// <summary>todo 26：标题栏颜色跟随应用内主题（深/浅），而非 Windows 系统主题。
    /// todo 29：独立顶层窗口（无 Owner）——级联定位以锚窗口（设置窗口）为基准。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (_anchor is not null)
        {
            var (x, y) = WindowCascade.Next(_anchor, Width, Height);
            Left = x;
            Top = y;
        }
        // 主题取当前已生效设置（_data 可能是设置窗口的未保存草稿，主题只随重启生效，
        // 因此磁盘上的 settings 才是本进程实际应用的主题）。
        var theme = _settingsService.Load().Theme;
        TitleBarTheme.Apply(this, !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>关闭即递减级联计数（todo 29）：与 SettingsWindow/SummaryWindow 同一约定。</summary>
    protected override void OnClosed(EventArgs e)
    {
        WindowCascade.Release();
        base.OnClosed(e);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    // ---------------- 透明度滑块 ----------------

    private void OnCoverOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // InitializeComponent 期间 CoverOpacityValue 可能尚未构造。
        if (CoverOpacityValue is not null)
        {
            _data.CardOpacity = e.NewValue / 100.0;
            CoverOpacityValue.Text = $"{e.NewValue:F0}%";
            RenderPreview();
        }
    }

    // ---------------- cover 渲染（与 CardBackground 同一套数学） ----------------

    /// <summary>
    /// 取景框在图片上的归一化矩形（0~1 图片坐标）与 zoom/offset 的关系——与
    /// CardBackground.UpdateCoverViewbox 逐字同式（s、vwn/vhn、left/top 全部一致），
    /// 仅把"元素实际尺寸"换成便签规范卡片常量 (CardW, CardH)：
    ///   s = max(CardW/pw, CardH/ph)（cover 基准等比铺满）→ vwn = CardW/(s·z)/pw；
    ///   left = (1-vwn)/2·(1-ox)（ox=±1 → 取景框该侧边缘对齐图片边缘）。
    /// 预览舞台上的图片与取景框按同一 rect 摆放 ⇒ 预览所见 = 保存后便签展开态渲染。
    /// </summary>
    private void GetCoverWindowRect(out double vwn, out double vhn, out double left, out double top)
    {
        double pw = _bitmap!.PixelWidth;
        double ph = _bitmap.PixelHeight;
        double s = Math.Max(CardW / pw, CardH / ph);
        double z = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        vwn = Math.Clamp(CardW / (s * z) / pw, 1e-6, 1.0);
        vhn = Math.Clamp(CardH / (s * z) / ph, 1e-6, 1.0);
        double ox = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
        double oy = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
        left = (1 - vwn) / 2 * (1 - ox);
        top = (1 - vhn) / 2 * (1 - oy);
    }

    /// <summary>
    /// 重放预览：① 取景框按舞台适配摆放（规范 274×438 等比缩放、居中）；
    /// ② 图片按取景框 rect 摆放——图片比例 = 取景框宽 / rect 宽（框内像素 = 保存后卡片像素），
    /// 图片超出取景框的部分延伸到舞台（可见，框外压暗）；
    /// ③ 框内遮罩与框外压暗（可读性/醒目性）；④ 不透明度（CardOpacity）+ 缩放文本。
    /// 布局未完成时仅更新文本，OnLoaded/OnStageSizeChanged 会重放。
    /// </summary>
    private void RenderPreview()
    {
        double zoom = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        CoverZoomText.Text = $"缩放 {zoom * 100:F0}% · 滚轮缩放 / 拖动图片平移";
        double sw = CoverStage.ActualWidth;
        double sh = CoverStage.ActualHeight;
        if (_bitmap is null)
        {
            CoverImage.Visibility = Visibility.Collapsed;
            CoverFrame.Visibility = Visibility.Collapsed;
            foreach (var r in new[] { FrameShade, DimL, DimR, DimT, DimB })
            {
                r.Visibility = Visibility.Collapsed;
            }
            CoverHint.Visibility = Visibility.Visible;
            return;
        }
        CoverImage.Visibility = Visibility.Visible;
        CoverFrame.Visibility = Visibility.Visible;
        foreach (var r in new[] { FrameShade, DimL, DimR, DimT, DimB })
        {
            r.Visibility = Visibility.Visible;
        }
        CoverHint.Visibility = Visibility.Collapsed;
        if (sw <= 0 || sh <= 0)
        {
            return;   // 布局未完成：OnLoaded/SizeChanged 重放
        }

        // 取景框（规范 274×438 等比缩放适配舞台，居中）。
        const double pad = 8;
        double vw = Math.Min(sw - 2 * pad, (sh - 2 * pad) * CardW / CardH);
        double vh = vw * CardH / CardW;
        double fx = (sw - vw) / 2;
        double fy = (sh - vh) / 2;

        GetCoverWindowRect(out double vwn, out double vhn, out double left, out double top);
        double pw = _bitmap.PixelWidth;
        double ph = _bitmap.PixelHeight;
        // 图片比例 = 取景框宽 / 取景框内图片像素宽（== 保存后卡片内图片比例）。
        double k = vw / (vwn * pw);
        double imgW = k * pw;
        double imgH = k * ph;

        // 图片左上角 = 取景框左上角 − rect 左上角偏移（图片跟随 offset/zoom，取景框不动）。
        CoverImage.Width = imgW;
        CoverImage.Height = imgH;
        CoverImage.Source = _bitmap;
        Canvas.SetLeft(CoverImage, fx - left * imgW);
        Canvas.SetTop(CoverImage, fy - top * imgH);

        // 取景框 + 框内遮罩（与 CardBackground.Apply 同一公式 → 像素级所见即所得）。
        CoverFrame.Width = vw;
        CoverFrame.Height = vh;
        Canvas.SetLeft(CoverFrame, fx);
        Canvas.SetTop(CoverFrame, fy);
        FrameShade.Width = vw;
        FrameShade.Height = vh;
        Canvas.SetLeft(FrameShade, fx);
        Canvas.SetTop(FrameShade, fy);
        FrameShade.Opacity = Math.Clamp(Math.Min(0.25, 1.0 - _data.CardOpacity), 0.05, 0.25);

        // 框外压暗（QQ 风格：取景框外图片仍可见但变暗；压在图片上、框外区域）。
        const double dimOpacity = 0.55;
        PositionDim(DimL, 0, 0, fx, sh);
        PositionDim(DimR, fx + vw, 0, sw - fx - vw, sh);
        PositionDim(DimT, fx, 0, vw, fy);
        PositionDim(DimB, fx, fy + vh, vw, sh - fy - vh);
        foreach (var r in new[] { DimL, DimR, DimT, DimB })
        {
            r.Opacity = dimOpacity;
        }

        // 图片层不透明度 = 卡片透明度（与 CardBackground.Apply 同语义）。
        CoverImage.Opacity = Math.Clamp(_data.CardOpacity, 0.50, 0.95);

        // 无图提示居中。
        Canvas.SetLeft(CoverHint, (sw - CoverHint.ActualWidth) / 2);
        Canvas.SetTop(CoverHint, (sh - CoverHint.ActualHeight) / 2);
    }

    private static void PositionDim(Rectangle r, double x, double y, double w, double h)
    {
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        r.Width = Math.Max(0, w);
        r.Height = Math.Max(0, h);
    }

    // ---------------- 交互：拖动图片平移 + 滚轮缩放（todo 30） ----------------

    /// <summary>抓住整张图片平移（语义：拖动图片，图片跟随鼠标；取景框不动）。</summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap is null)
        {
            return;
        }
        _panning = true;
        _dragStart = e.GetPosition(CoverStage);
        _startOffsetX = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
        _startOffsetY = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
        CoverImageCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
        {
            return;
        }
        var pos = e.GetPosition(CoverStage);
        GetCoverWindowRect(out double vwn, out double vhn, out _, out _);
        // 平移：拖拽像素 ÷ 该方向最大可平移像素 → 归一化 offset。
        // 最大可平移 = 取景框从图片最左扫到最右需拖动图片的像素 = (1-vwn)·Vw/(2·vwn)
        // （vwn = 取景框内图片宽占比；旧实现漏 /vwn 因子 → 拖动比鼠标快 → 保存后与预览
        // 显示偏差——本次修正，拖动图片严格跟随鼠标）。
        double maxPxX = (1 - vwn) * CoverFrame.ActualWidth / (2 * vwn);
        double maxPxY = (1 - vhn) * CoverFrame.ActualHeight / (2 * vhn);
        double dx = pos.X - _dragStart.X;
        double dy = pos.Y - _dragStart.Y;
        if (maxPxX > 0.5)
        {
            _data.BackgroundOffsetX = Math.Clamp(_startOffsetX + dx / maxPxX, -1, 1);
        }
        if (maxPxY > 0.5)
        {
            _data.BackgroundOffsetY = Math.Clamp(_startOffsetY + dy / maxPxY, -1, 1);
        }
        RenderPreview();
        e.Handled = true;
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning)
        {
            return;
        }
        _panning = false;
        CoverImageCanvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>
    /// 滚轮缩放（替代旧四角手柄）：每次 ±10%，钳制 [1, CoverMaxZoom]（下限 = cover 铺满基准）。
    /// 锚点 = 取景框中心在图片归一化坐标中的点（cx, cy）——缩放后保持不动，取景框内
    /// 看到的内容围绕中心放大/缩小（与 CardBackground 渲染同一定义，所见即所得）。
    /// </summary>
    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_bitmap is null)
        {
            return;
        }
        e.Handled = true;
        double z0 = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        double z1 = Math.Clamp(z0 * (e.Delta > 0 ? CoverWheelStep : 1.0 / CoverWheelStep), 1.0, CoverMaxZoom);
        if (Math.Abs(z1 - z0) < 1e-9)
        {
            return;
        }
        GetCoverWindowRect(out double vwn0, out double vhn0, out _, out _);
        double ox0 = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
        double oy0 = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
        double cx = (1 - ox0 * (1 - vwn0)) / 2;   // 取景框中心 = left + vwn/2
        double cy = (1 - oy0 * (1 - vhn0)) / 2;
        double vwn1 = vwn0 * z0 / z1;
        double vhn1 = vhn0 * z0 / z1;
        _data.BackgroundZoom = z1;
        // 保持锚点（图片归一化坐标）不动 → 反解新 offset：ox = (1-2cx)/(1-vwn)。
        _data.BackgroundOffsetX = (1 - vwn1) < 1e-6 ? 0 : Math.Clamp((1 - 2 * cx) / (1 - vwn1), -1, 1);
        _data.BackgroundOffsetY = (1 - vhn1) < 1e-6 ? 0 : Math.Clamp((1 - 2 * cy) / (1 - vhn1), -1, 1);
        RenderPreview();
    }

    // ---------------- 保存 / 取消 ----------------

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        // 写 cover 完整配置：填充方式 + 平移 + 缩放 + 卡片透明度 → 自动重启生效
        // （与设置窗口 DbPath/Theme 同一路径：先启动新进程、释放 Mutex、再退出）。
        _data.BackgroundFit = "cover";
        _data.BackgroundOffsetX = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
        _data.BackgroundOffsetY = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
        _data.BackgroundZoom = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        _data.CardOpacity = CoverOpacitySlider.Value / 100.0;

        try
        {
            _settingsService.Save(_data);
        }
        catch (Exception ex)
        {
            ShowToast($"保存失败：{ex.Message}");
            return;
        }

        if (Application.Current is App app && app.RestartForSettingsChange())
        {
            return;   // 应用正在重启，窗口由 Shutdown 关闭
        }
        ShowToast("重启失败，设置已保存，请手动重启生效");
    }

    // ---------------- 自绘提示 Toast（非原生对话框） ----------------

    private void ShowToast(string message)
    {
        CoverToastText.Text = message;
        CoverToast.Visibility = Visibility.Visible;
        CoverToast.Opacity = 0;
        CoverToast.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            var anim = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd,
            };
            anim.Completed += (_, _) => CoverToast.Visibility = Visibility.Collapsed;
            CoverToast.BeginAnimation(OpacityProperty, anim);
        };
        _toastTimer.Start();
    }
}
