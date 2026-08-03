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

namespace WorkLog.Views;

/// <summary>
/// Cover 背景设置独立子窗口（todo 25）：普通标准窗口（可拖动/任务栏/可最小化）。
/// 内容 = 完整便签外观预览（模拟 340×412 卡片，图片 cover 渲染在窗口上、文字占位之下）
/// + 拖动整张图片平移（BackgroundOffsetX/Y）+ 四角手柄等比例缩放（BackgroundZoom）
/// + 透明度滑块（CardOpacity，50%~95%）。保存 → 写 BackgroundFit=cover + offset/zoom/
/// CardOpacity → SettingsData.Save → 自动重启生效（与设置窗口同一路径）。
/// 预览渲染与 CardBackground 同一套 cover 数学（UniformToFill + 取景框 Viewbox），
/// 保证预览所见即便签实际渲染。
/// </summary>
public partial class CoverWindow : Window
{
    /// <summary>缩放上限（UI 钳制；SettingsService.Load 只保下限 ≥1）。</summary>
    private const double CoverMaxZoom = 10;
    /// <summary>角点手柄命中区（canvas 像素）。</summary>
    private const double CoverHandleHit = 10;
    /// <summary>手柄边长（canvas 像素）。</summary>
    private const double CoverHandleSize = 12;

    /// <summary>单例复用（与 SettingsWindow 同一模式）。</summary>
    private static CoverWindow? _instance;

    private readonly SettingsService _settingsService;
    private readonly SettingsData _data;
    /// <summary>仅用于级联定位的锚窗口（todo 29）：不设 Owner 关系，定位仍以设置窗口为基准。</summary>
    private readonly Window? _anchor;
    private BitmapImage? _bitmap;              // 预览图（null = 无图，预览区留空）
    private DispatcherTimer? _toastTimer;

    // ---- 交互状态（画布 = 预览卡坐标）----
    private bool _panning;                     // 正在拖动图片平移
    private bool _zooming;                     // 正在拖角手柄缩放
    private Point _dragStart;                  // 拖拽起点
    private double _startOffsetX;              // 拖拽起始平移（归一化）
    private double _startOffsetY;
    private double _startZoom;                 // 拖拽起始缩放
    private double _startVwn;                  // 拖拽起始取景框归一化宽/高
    private double _startVhn;
    private Point _zoomCenter;                 // 缩放锚点（画布坐标，= 预览卡中心）

    private CoverWindow(SettingsData data, SettingsService service, Window? anchor)
    {
        InitializeComponent();
        _data = data;
        _settingsService = service;
        _anchor = anchor;
        _bitmap = CardBackground.TryLoadImage(_data.BackgroundImagePath ?? string.Empty);
        PreviewTitle.Text = _data.WidgetTitle;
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
    /// 取景框归一化矩形（0~1 图片坐标）与当前 zoom/offset 的关系：
    ///   s = max(cw/pw, ch/ph)（cover 基准等比铺满）→ vwn = cw/(s·z)/pw、vhn = ch/(s·z)/ph；
    ///   left = (1-vwn)/2·(1-ox)（ox=±1 → 取景框该侧边缘对齐图片边缘）。
    /// </summary>
    private void GetCoverWindowRect(out double vwn, out double vhn, out double left, out double top)
    {
        double pw = _bitmap!.PixelWidth;
        double ph = _bitmap.PixelHeight;
        double cw = PreviewCard.ActualWidth;
        double ch = PreviewCard.ActualHeight;
        double s = Math.Max(cw / pw, ch / ph);
        double z = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        vwn = Math.Clamp(cw / (s * z) / pw, 1e-6, 1.0);
        vhn = Math.Clamp(ch / (s * z) / ph, 1e-6, 1.0);
        double ox = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
        double oy = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
        left = (1 - vwn) / 2 * (1 - ox);
        top = (1 - vhn) / 2 * (1 - oy);
    }

    /// <summary>
    /// 重放预览：图片层 cover 取景框 + 不透明度（CardOpacity）+ 中层遮罩（可读性压暗，
    /// 与 CardBackground.Apply 完全一致）+ 四角手柄摆放 + 缩放文本。
    /// 布局未完成时仅更新文本，OnLoaded 会重放。
    /// </summary>
    private void RenderPreview()
    {
        double zoom = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
        CoverZoomText.Text = $"缩放 {zoom * 100:F0}% · 拖动图片平移 / 拖角等比例缩放";
        if (_bitmap is null)
        {
            CardImageLayer.Background = null;
            return;
        }
        if (PreviewCard.ActualWidth <= 0)
        {
            return;   // 布局未完成：OnLoaded 重放
        }
        GetCoverWindowRect(out double vwn, out double vhn, out double left, out double top);
        double pw = _bitmap.PixelWidth;
        double ph = _bitmap.PixelHeight;
        var brush = new ImageBrush(_bitmap)
        {
            Stretch = Stretch.UniformToFill,   // 等比铺满：短边贴齐、长边超出（由 Viewbox 收窄）
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(left * pw, top * ph, vwn * pw, vhn * ph),
        };
        brush.Freeze();
        CardImageLayer.Background = brush;
        CardImageLayer.Opacity = Math.Clamp(_data.CardOpacity, 0.50, 0.95);
        CardShadeLayer.Background = new SolidColorBrush(Colors.Black);
        CardShadeLayer.Opacity = Math.Clamp(Math.Min(0.25, 1.0 - _data.CardOpacity), 0.05, 0.25);
        // 四角手柄固定贴预览卡四角（预览卡 = 取景框本身）。
        double w = PreviewCard.ActualWidth;
        double h = PreviewCard.ActualHeight;
        PlaceHandle(HandleTL, 0, 0);
        PlaceHandle(HandleTR, w - CoverHandleSize, 0);
        PlaceHandle(HandleBL, 0, h - CoverHandleSize);
        PlaceHandle(HandleBR, w - CoverHandleSize, h - CoverHandleSize);
    }

    private static void PlaceHandle(Border handle, double x, double y)
    {
        Canvas.SetLeft(handle, x);
        Canvas.SetTop(handle, y);
    }

    /// <summary>角点手柄命中：距任一四角手柄中心（手柄贴预览卡四角、边长 12px）≤
    /// CoverHandleHit 返回 true。命中中心 = 手柄中心（w-6/h-6 等）——若按卡角判断，
    /// 手柄外沿（卡角-12px 处）可点区域会落在命中区（10px）之外，点击无效（todo 25 实测）。</summary>
    private bool HitCoverCorner(Point pos, double w, double h)
    {
        double hc = CoverHandleSize / 2;
        Point[] centers =
        {
            new(hc, hc),
            new(w - hc, hc),
            new(hc, h - hc),
            new(w - hc, h - hc),
        };
        foreach (var c in centers)
        {
            if (Math.Abs(pos.X - c.X) <= CoverHandleHit && Math.Abs(pos.Y - c.Y) <= CoverHandleHit)
            {
                return true;
            }
        }
        return false;
    }

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    // ---------------- 交互：拖动图片平移 + 四角手柄等比例缩放 ----------------

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap is null)
        {
            return;
        }
        var pos = e.GetPosition(PreviewOverlay);
        double w = PreviewCard.ActualWidth;
        double h = PreviewCard.ActualHeight;
        if (HitCoverCorner(pos, w, h))
        {
            // 四角手柄：等比例缩放（以预览卡中心为锚，拖出放大 / 拖入缩小，下限 1）。
            _zooming = true;
            _dragStart = pos;
            _startZoom = Math.Clamp(_data.BackgroundZoom, 1.0, CoverMaxZoom);
            GetCoverWindowRect(out _startVwn, out _startVhn, out _, out _);
            _zoomCenter = new Point(w / 2, h / 2);
            PreviewOverlay.Cursor = Cursors.SizeNWSE;
        }
        else
        {
            // 抓住整张图片平移（语义：拖动图片，图片跟随鼠标）。
            _panning = true;
            _dragStart = pos;
            _startOffsetX = Math.Clamp(_data.BackgroundOffsetX, -1, 1);
            _startOffsetY = Math.Clamp(_data.BackgroundOffsetY, -1, 1);
            PreviewOverlay.Cursor = Cursors.SizeAll;
        }
        PreviewOverlay.CaptureMouse();
        e.Handled = true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning && !_zooming)
        {
            return;
        }
        var pos = e.GetPosition(PreviewOverlay);
        if (_panning)
        {
            // 平移：拖拽像素 ÷ 该方向最大可平移像素（(1-vwn)/2 × 卡片尺寸）→ 归一化 offset。
            // 方向语义：拖动图片向右（dx>0）→ 图片右移 → 取景框露出图片更左的部分
            // （ox 增大，渲染 left 减小——与 CardBackground 同一约定）。
            GetCoverWindowRect(out double vwn, out double vhn, out _, out _);
            double cdx = pos.X - _dragStart.X;
            double cdy = pos.Y - _dragStart.Y;
            double maxPxX = (1 - vwn) / 2 * PreviewCard.ActualWidth;
            double maxPxY = (1 - vhn) / 2 * PreviewCard.ActualHeight;
            if (maxPxX > 0.5)
            {
                _data.BackgroundOffsetX = Math.Clamp(_startOffsetX + cdx / maxPxX, -1, 1);
            }
            if (maxPxY > 0.5)
            {
                _data.BackgroundOffsetY = Math.Clamp(_startOffsetY + cdy / maxPxY, -1, 1);
            }
        }
        else
        {
            // 四角手柄等比例缩放：以拖拽起始的预览卡中心为锚，手柄到中心的距离比驱动 zoom
            // （拖出放大 / 拖入缩小），缩放后重算 offset 保持锚点（图片归一化坐标）不动。
            double d0 = Distance(_dragStart, _zoomCenter);
            double d1 = Distance(pos, _zoomCenter);
            if (d0 > 1 && d1 > 1)
            {
                double zoom = Math.Clamp(_startZoom * (d1 / d0), 1.0, CoverMaxZoom);
                double vwn = _startVwn * _startZoom / zoom;
                double vhn = _startVhn * _startZoom / zoom;
                // 锚点（图片归一化坐标）＝ 起始取景框中心：cx = (1 - ox·(1-vwn))/2。
                double cx = (1 - _startOffsetX * (1 - _startVwn)) / 2;
                double cy = (1 - _startOffsetY * (1 - _startVhn)) / 2;
                double ox = 1 - vwn < 1e-6 ? 0 : Math.Clamp((1 - 2 * cx) / (1 - vwn), -1, 1);
                double oy = 1 - vhn < 1e-6 ? 0 : Math.Clamp((1 - 2 * cy) / (1 - vhn), -1, 1);
                _data.BackgroundZoom = zoom;
                _data.BackgroundOffsetX = ox;
                _data.BackgroundOffsetY = oy;
            }
        }
        RenderPreview();
        e.Handled = true;
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning && !_zooming)
        {
            return;
        }
        _panning = false;
        _zooming = false;
        PreviewOverlay.Cursor = Cursors.SizeAll;
        PreviewOverlay.ReleaseMouseCapture();
        e.Handled = true;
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
