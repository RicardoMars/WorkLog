using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WorkLog.Services;
// WPF + WinForms 双启用：以下类型与 WinForms 同名，按项目约定用 using 别名消歧。
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace WorkLog.Views;

/// <summary>
/// 设置中心（todo 15）：数据库文件路径（核心，切换后自动重启生效）/ 全局热键 /
/// 开机自启 / 默认锁定 / 主题 / 自动收缩 / 标题。
/// todo 25：改普通标准窗口（系统标题栏/边框/任务栏/可最小化最大化、无卡片皮肤，
/// 底色随深/浅主题）；cover 填充方式的取景框交互移至独立 CoverWindow（本窗口
/// 仅保留 fill/fit/center/tile 的裁剪选区预览 + "打开背景设置"入口）。
/// 保存规则：DbPath/Theme/卡片外观变化 → 保存后自动重启（先启动新进程再释放 Mutex，
/// 避免新进程抢不到单实例锁）；其余设置下次启动生效（自绘 Toast 提示，无原生 MessageBox）。
/// </summary>
public partial class SettingsWindow : Window
{
    private const string DefaultTitle = "📋 工作日志";
    private const string DefaultHotkey = "Ctrl+Alt+L";
    private const string DefaultTheme = "dark";
    private const string LightTheme = "light";

    // 热键修饰键位（与 HotkeyService 常量一致：Ctrl=2 / Alt=1 / Shift=4）。
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint ModShift = 0x0004;

    private readonly SettingsService _settingsService = new();
    private readonly SettingsData _data;
    /// <summary>打开窗口时的设置快照：DbPath/Theme 切换保存后若自动重启失败，用它回滚。</summary>
    private readonly SettingsData _original;
    private DispatcherTimer? _toastTimer;
    /// <summary>恢复按钮二次确认状态（恢复会覆盖当前库，必须点两次）。</summary>
    private bool _restoreConfirmPending;
    private DispatcherTimer? _restoreConfirmTimer;

    /// <summary>
    /// 仅用于级联定位的锚窗口（todo 29）：设置窗口已脱离 Owner 关系（独立顶层窗口，
    /// 不再跟随主窗口 HWND_BOTTOM 钉底被压底），但打开时的级联位置仍以主窗口为基准。
    /// 必须在 Show() 之前设置；不建立任何窗口隶属关系。
    /// </summary>
    public Window? PositionAnchor { get; set; }

    // ---- 裁剪预览状态（todo 17；fill/fit/center/tile 用；cover 已移至 CoverWindow）----
    /// <summary>拖拽命中模式：内部平移 / 边缘与角点缩放。</summary>
    private enum CropDragMode { None, Move, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }
    private BitmapImage? _previewBitmap;        // 当前预览图片（null = 无图，预览区隐藏）
    private Rect _cropRect = new(0, 0, 1, 1);   // 当前归一化裁剪矩形（0~1）
    private CropDragMode _cropDragMode = CropDragMode.None;
    private Point _cropDragStart;               // 拖拽起点（canvas 坐标）
    private Rect _cropDragStartRect;            // 拖拽起始归一化矩形
    private const double CropEdgeHit = 8;       // 边缘命中区（canvas 像素）
    private const double CropMinSize = 0.05;    // 归一化最小宽/高（防退化矩形）

    public SettingsWindow()
    {
        InitializeComponent();
        _data = _settingsService.Load();
        _original = Clone(_data);
        PopulateControls();
    }

    private static SettingsData Clone(SettingsData s) => new()
    {
        Hotkey = s.Hotkey,
        WindowX = s.WindowX,
        WindowY = s.WindowY,
        AutoStart = s.AutoStart,
        WindowLocked = s.WindowLocked,
        DbPath = s.DbPath,
        Theme = s.Theme,
        AutoCollapse = s.AutoCollapse,
        WidgetTitle = s.WidgetTitle,
        CardOpacity = s.CardOpacity,
        BackgroundImagePath = s.BackgroundImagePath,
        BackgroundFit = s.BackgroundFit,
        BackgroundCrop = s.BackgroundCrop,
        BackgroundOffsetX = s.BackgroundOffsetX,   // todo 24
        BackgroundOffsetY = s.BackgroundOffsetY,   // todo 24
        BackgroundZoom = s.BackgroundZoom,         // todo 24
        LastBackupAt = s.LastBackupAt,             // todo 34
    };

    private void PopulateControls()
    {
        // 路径框显示配置值（null → 空，见下方"留空使用默认"提示）。
        DbPathBox.Text = _data.DbPath ?? string.Empty;
        HotkeyBox.Text = _data.Hotkey;
        AutoStartBox.IsChecked = _data.AutoStart;
        LockedBox.IsChecked = _data.WindowLocked;
        ThemeBox.SelectedIndex = string.Equals(_data.Theme, LightTheme, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        AutoCollapseBox.IsChecked = _data.AutoCollapse;
        TitleBox.Text = _data.WidgetTitle;
        // todo 17 主题扩展：透明度 / 背景图 / 填充方式 / 裁剪（裁剪在 BgImageBox.Text 赋值
        // 触发的 TextChanged → LoadCropPreview 中恢复）。
        OpacitySlider.Value = Math.Clamp(_data.CardOpacity * 100, OpacitySlider.Minimum, OpacitySlider.Maximum);
        // 显式同步百分比文本：Slider 默认 Value 即 Minimum(50)，若配置值恰为 50 则
        // ValueChanged 不会触发（OnOpacityChanged 不执行），文本会永远为空。
        OpacityValue.Text = $"{OpacitySlider.Value:F0}%";
        BgImageBox.Text = _data.BackgroundImagePath ?? string.Empty;
        BgFitBox.SelectedIndex = _data.BackgroundFit switch
        {
            "fit" => 1,
            "center" => 2,
            "tile" => 3,
            "cover" => 4,
            _ => 0,
        };
        // todo 34 备份区：上次备份时间（null = 从未备份）。
        BackupInfoText.Text = _data.LastBackupAt is DateTime last
            ? $"上次备份：{last:yyyy-MM-dd HH:mm}"
            : "从未备份";
        // 轮转备份列表（设置窗口打开时即可选择恢复）。
        RefreshBackupList();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 打开即聚焦路径框并全选：自动化（smoke）可直接键入新路径覆盖旧值。
        DbPathBox.Focus();
        DbPathBox.SelectAll();
        // 窗口布局完成后重放预览（裁剪选区或 cover 取景框；构造期 ActualWidth=0，
        // 摆放会跳过，OnLoaded 时 ActualWidth 已就绪）。
        RefreshPreviewMode();
        // todo 26：打开即到前台（普通窗口标准行为，非置顶）——从托盘/菜单打开时
        // 进程可能不是前台进程，Windows 前台锁会拒绝 SetForegroundWindow，
        // TitleBarTheme 内部用 AttachThreadInput 兼容。
        TitleBarTheme.ActivateToForeground(this);
        FadeIn();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 级联偏移（todo 16）：打开位置 = 锚窗口 + Step*_active，不再与汇总窗口完全重叠
        // （WindowStartupLocation 已改 Manual；OnClosed 配 Release 递减计数）。
        // todo 29：只用锚窗口定位，不设 Owner（独立顶层窗口，不受主窗口钉底 z 序牵连）。
        if (PositionAnchor is not null)
        {
            var (x, y) = WindowCascade.Next(PositionAnchor, Width, Height);
            Left = x;
            Top = y;
        }
        // 级联位置已钳制进工作区；此兜底保证任何情况下窗口完整在屏内。
        ClampToWorkArea();
        // todo 26：标题栏颜色跟随应用内主题（深/浅），而非 Windows 系统主题。
        TitleBarTheme.Apply(this, !string.Equals(_data.Theme, LightTheme, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>关闭即递减级联计数（todo 16）：重开窗口时回到可用偏移。</summary>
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
            FadeOutAndClose();
        }
    }

    // ---------------- 数据库路径 ----------------

    private void OnBrowseDbClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择数据库文件（可输入新路径）",
            Filter = "数据库文件 (*.db)|*.db|所有文件 (*.*)|*.*",
            CheckFileExists = false,
            CheckPathExists = false,
            AddExtension = true,
            DefaultExt = ".db",
            FileName = DbPathBox.Text,
        };
        var dir = Path.GetDirectoryName(DbPathBox.Text);
        if (!string.IsNullOrEmpty(dir))
        {
            dialog.InitialDirectory = dir;
        }
        if (dialog.ShowDialog(this) == true)
        {
            DbPathBox.Text = dialog.FileName;
        }
    }

    private void OnDbDefaultClick(object sender, RoutedEventArgs e)
    {
        DbPathBox.Text = string.Empty;   // 空 = 默认 %APPDATA%\WorkLog\worklog.db
        DbPathBox.Focus();
    }

    // ---------------- 全局热键 ----------------

    private void OnHotkeyLostFocus(object sender, RoutedEventArgs e)
    {
        ApplyHotkeyValidation();
    }

    /// <summary>校验热键框：非法输入回退默认 Ctrl+Alt+L（并在框内直接修正）。</summary>
    private void ApplyHotkeyValidation()
    {
        var text = HotkeyBox.Text.Trim();
        if (TryParseHotkey(text, out var normalized))
        {
            HotkeyBox.Text = normalized;
            return;
        }
        HotkeyBox.Text = DefaultHotkey;
        ShowToast("热键格式无效，已回退 Ctrl+Alt+L");
    }

    /// <summary>
    /// 解析 "Ctrl+Alt+L" 格式：Ctrl/Alt/Shift 修饰键（大小写不敏感）+ 单个字母/数字键；
    /// 至少一个修饰键。合法返回规范化描述（如 "Ctrl+Alt+K"），非法返回 false。
    /// 与 HotkeyService.ParseHotkey 同一套规则（VK 码 = ASCII 码）。
    /// </summary>
    private static bool TryParseHotkey(string spec, out string normalized)
    {
        normalized = spec;
        uint modifiers = 0;
        var keys = new List<string>();
        foreach (var token in (spec ?? string.Empty)
                     .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModControl;
                    break;
                case "alt":
                    modifiers |= ModAlt;
                    break;
                case "shift":
                    modifiers |= ModShift;
                    break;
                default:
                    keys.Add(token);
                    break;
            }
        }
        bool valid = modifiers != 0 && keys.Count == 1 && keys[0].Length == 1 &&
                     char.IsLetterOrDigit(keys[0][0]);
        if (!valid)
        {
            return false;
        }
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        parts.Add(keys[0].ToUpperInvariant());
        normalized = string.Join("+", parts);
        return true;
    }

    // ---------------- 主题扩展：透明度 / 背景图 / 填充 / 裁剪（todo 17） ----------------

    /// <summary>透明度滑块变化 → 同步百分比文本（50%~95%）。</summary>
    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // InitializeComponent 期间 OpacityValue 可能尚未构造（滑块 Value 被 Minimum 钳制触发事件）。
        if (OpacityValue is not null)
        {
            OpacityValue.Text = $"{e.NewValue:F0}%";
        }
    }

    private void OnBrowseBgClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择背景图片",
            Filter = "图片文件 (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            BgImageBox.Text = dialog.FileName;
        }
    }

    private void OnBgClearClick(object sender, RoutedEventArgs e)
    {
        BgImageBox.Text = string.Empty;   // 空 = 无背景图，卡片回退主题渐变
        BgImageBox.Focus();
    }

    /// <summary>背景图路径变化 → 重载预览（换图时裁剪重置为全图；同路径恢复已存裁剪）。
    /// 预览模式（裁剪/cover）随当前填充方式切换。</summary>
    private void OnBgImageTextChanged(object sender, TextChangedEventArgs e) => LoadCropPreview();

    /// <summary>填充方式下拉变化 → 切换预览交互模式（cover：取景框平移/缩放；其余：裁剪选区）。</summary>
    private void OnBgFitChanged(object sender, SelectionChangedEventArgs e) => RefreshPreviewMode();

    private void LoadCropPreview()
    {
        var path = BgImageBox.Text?.Trim() ?? string.Empty;
        var bitmap = string.IsNullOrEmpty(path) ? null : CardBackground.TryLoadImage(path);
        _previewBitmap = bitmap;
        bool hasImage = bitmap is not null;
        CropPreview.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        if (!hasImage)
        {
            CropValueText.Text = string.IsNullOrEmpty(path) ? "未选择图片" : "图片无效或不存在";
            RefreshPreviewMode();   // 无图：cover 交互同样隐藏
            return;
        }
        CropPreviewImage.Source = bitmap;
        // 换图（与已存路径不一致）→ 裁剪重置为全图；否则恢复已存裁剪（已校验，不会失败）。
        bool samePath = string.Equals(path, _data.BackgroundImagePath, StringComparison.OrdinalIgnoreCase);
        _cropRect = samePath && SettingsData.TryParseCrop(_data.BackgroundCrop,
            out double cx, out double cy, out double cw, out double ch)
            ? new Rect(cx, cy, cw, ch)
            : new Rect(0, 0, 1, 1);
        RefreshPreviewMode();
    }

    /// <summary>
    /// 预览模式分发（todo 25）：填充方式 = cover → 显示"打开背景设置"入口
    /// （独立 CoverWindow 承载取景框平移/缩放），隐藏裁剪选区预览；
    /// 其余填充方式 → 显示裁剪选区交互（fill/fit/center/tile 原样保留）。
    /// </summary>
    private void RefreshPreviewMode()
    {
        // InitializeComponent 期间（事件在 XAML 解析时触发）控件可能尚未构造。
        if (CropSelection is null || CoverButtonPanel is null)
        {
            return;
        }
        bool cover = FitFromIndex(BgFitBox.SelectedIndex) == "cover";
        bool hasImage = _previewBitmap is not null;
        bool showCrop = !cover && hasImage;
        CropPreview.Visibility = showCrop ? Visibility.Visible : Visibility.Collapsed;
        CropValueText.Visibility = showCrop ? Visibility.Visible : Visibility.Collapsed;
        CoverButtonPanel.Visibility = cover && hasImage ? Visibility.Visible : Visibility.Collapsed;
        CoverNoImageHint.Visibility = cover && !hasImage ? Visibility.Visible : Visibility.Collapsed;
        if (showCrop)
        {
            UpdateCropVisual();
        }
    }

    /// <summary>
    /// 打开独立 Cover 背景设置窗口（todo 25）：先把当前表单草稿同步进 _data
    /// （图片路径/透明度/填充方式=cover），使 CoverWindow 预览反映用户正要保存的内容。
    /// </summary>
    private void OnOpenCoverClick(object sender, RoutedEventArgs e)
    {
        _data.BackgroundImagePath = NormalizeBgPath(BgImageBox.Text);
        _data.CardOpacity = OpacitySlider.Value / 100.0;
        _data.BackgroundFit = "cover";
        CoverWindow.Open(this, _data, _settingsService);
    }

    // ---- 裁剪框交互：边缘/角点拖拽缩放、内部拖拽平移（不拉伸变形，预览 Uniform 显示）----

    /// <summary>预览区内图片的显示矩形（canvas 坐标；Uniform 缩放 + 居中留边）。</summary>
    private Rect GetImageDisplayRect()
    {
        if (_previewBitmap is null)
        {
            return Rect.Empty;
        }
        double pw = _previewBitmap.PixelWidth;
        double ph = _previewBitmap.PixelHeight;
        double cw = CropCanvas.ActualWidth;
        double ch = CropCanvas.ActualHeight;
        if (pw <= 0 || ph <= 0 || cw <= 0 || ch <= 0)
        {
            return Rect.Empty;
        }
        double scale = Math.Min(cw / pw, ch / ph);
        double dw = pw * scale;
        double dh = ph * scale;
        return new Rect((cw - dw) / 2, (ch - dh) / 2, dw, dh);
    }

    /// <summary>鼠标位置命中模式：选中矩形外 = None；边缘/角点 = 缩放；内部 = 平移。</summary>
    private CropDragMode DetermineCropDragMode(Point pos)
    {
        var display = GetImageDisplayRect();
        if (display.IsEmpty || !display.Contains(pos))
        {
            return CropDragMode.None;
        }
        var sel = new Rect(
            display.X + _cropRect.X * display.Width,
            display.Y + _cropRect.Y * display.Height,
            _cropRect.Width * display.Width,
            _cropRect.Height * display.Height);
        if (!sel.Contains(pos))
        {
            return CropDragMode.None;
        }
        bool nearL = pos.X - sel.Left <= CropEdgeHit;
        bool nearR = sel.Right - pos.X <= CropEdgeHit;
        bool nearT = pos.Y - sel.Top <= CropEdgeHit;
        bool nearB = sel.Bottom - pos.Y <= CropEdgeHit;
        if (nearL && nearT) return CropDragMode.TopLeft;
        if (nearR && nearT) return CropDragMode.TopRight;
        if (nearL && nearB) return CropDragMode.BottomLeft;
        if (nearR && nearB) return CropDragMode.BottomRight;
        if (nearL) return CropDragMode.Left;
        if (nearR) return CropDragMode.Right;
        if (nearT) return CropDragMode.Top;
        if (nearB) return CropDragMode.Bottom;
        return CropDragMode.Move;
    }

    private void OnCropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_previewBitmap is null)
        {
            return;
        }
        var cropPos = e.GetPosition(CropCanvas);
        var mode = DetermineCropDragMode(cropPos);
        if (mode == CropDragMode.None)
        {
            return;
        }
        _cropDragMode = mode;
        _cropDragStart = cropPos;
        _cropDragStartRect = _cropRect;
        CropCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnCropMouseMove(object sender, MouseEventArgs e)
    {
        if (_cropDragMode == CropDragMode.None || _previewBitmap is null)
        {
            return;
        }
        var pos = e.GetPosition(CropCanvas);
        var display = GetImageDisplayRect();
        if (display.IsEmpty)
        {
            return;
        }
        // 指针的归一化坐标（钳制 0~1，防止拖出图片区域导致矩形越界）。
        double nx = Math.Clamp((pos.X - display.X) / display.Width, 0, 1);
        double ny = Math.Clamp((pos.Y - display.Y) / display.Height, 0, 1);
        double dx = (pos.X - _cropDragStart.X) / display.Width;
        double dy = (pos.Y - _cropDragStart.Y) / display.Height;
        var r = _cropDragStartRect;
        double min = CropMinSize;
        double x = r.X, y = r.Y, w = r.Width, h = r.Height;
        switch (_cropDragMode)
        {
            case CropDragMode.Move:
                x = Math.Clamp(r.X + dx, 0, 1 - r.Width);
                y = Math.Clamp(r.Y + dy, 0, 1 - r.Height);
                break;
            case CropDragMode.Left:
                x = Math.Clamp(Math.Min(nx, r.Right - min), 0, r.Right - min);
                w = r.Right - x;
                break;
            case CropDragMode.Right:
                w = Math.Clamp(nx - r.X, min, 1 - r.X);
                break;
            case CropDragMode.Top:
                y = Math.Clamp(Math.Min(ny, r.Bottom - min), 0, r.Bottom - min);
                h = r.Bottom - y;
                break;
            case CropDragMode.Bottom:
                h = Math.Clamp(ny - r.Y, min, 1 - r.Y);
                break;
            case CropDragMode.TopLeft:
                x = Math.Clamp(Math.Min(nx, r.Right - min), 0, r.Right - min);
                w = r.Right - x;
                y = Math.Clamp(Math.Min(ny, r.Bottom - min), 0, r.Bottom - min);
                h = r.Bottom - y;
                break;
            case CropDragMode.TopRight:
                w = Math.Clamp(nx - r.X, min, 1 - r.X);
                y = Math.Clamp(Math.Min(ny, r.Bottom - min), 0, r.Bottom - min);
                h = r.Bottom - y;
                break;
            case CropDragMode.BottomLeft:
                x = Math.Clamp(Math.Min(nx, r.Right - min), 0, r.Right - min);
                w = r.Right - x;
                h = Math.Clamp(ny - r.Y, min, 1 - r.Y);
                break;
            case CropDragMode.BottomRight:
                w = Math.Clamp(nx - r.X, min, 1 - r.X);
                h = Math.Clamp(ny - r.Y, min, 1 - r.Y);
                break;
        }
        _cropRect = new Rect(x, y, w, h);
        UpdateCropVisual();
        e.Handled = true;
    }

    private void OnCropMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_cropDragMode == CropDragMode.None)
        {
            return;
        }
        _cropDragMode = CropDragMode.None;
        CropCanvas.ReleaseMouseCapture();
        // 裁剪值已随拖拽实时写入 _data.BackgroundCrop（UpdateCropVisual）。
        e.Handled = true;
    }

    /// <summary>两点欧氏距离（缩放手柄比例用）。</summary>
    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>按当前归一化矩形摆放选区框 + 同步文本与 _data.BackgroundCrop（钳制 0~1）。
    /// 裁剪值（保存语义）在任何布局状态下都先写入——布局未完成时仅跳过选区框摆放
    /// （OnLoaded 会重放），绝不让"预览刚显示、ActualWidth 仍为 0"的时序吞掉裁剪值。</summary>
    private void UpdateCropVisual()
    {
        if (_previewBitmap is null)
        {
            return;
        }
        _data.BackgroundCrop = FormatCrop(_cropRect);
        CropValueText.Text = $"选区：{_data.BackgroundCrop}";
        var display = GetImageDisplayRect();
        if (display.IsEmpty)
        {
            return;   // 布局未完成（窗口未显示），OnLoaded 会重放
        }
        CropSelection.Width = _cropRect.Width * display.Width;
        CropSelection.Height = _cropRect.Height * display.Height;
        Canvas.SetLeft(CropSelection, display.X + _cropRect.X * display.Width);
        Canvas.SetTop(CropSelection, display.Y + _cropRect.Y * display.Height);
    }

    /// <summary>归一化矩形 → "x,y,w,h"（去尾零，如 0,0,0.5,0.5）。</summary>
    private static string FormatCrop(Rect r) =>
        $"{F(r.X)},{F(r.Y)},{F(r.Width)},{F(r.Height)}";

    private static string F(double v) => v.ToString("0.####");

    // ---------------- 保存 ----------------

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ApplyHotkeyValidation();
        var hotkey = HotkeyBox.Text.Trim();
        var theme = ThemeBox.SelectedIndex == 1 ? LightTheme : DefaultTheme;
        var title = string.IsNullOrWhiteSpace(TitleBox.Text) ? DefaultTitle : TitleBox.Text.Trim();
        var newDbPath = NormalizeDbPath(DbPathBox.Text ?? string.Empty);
        var oldDbPath = NormalizeDbPath(_original.DbPath);
        bool dbPathChanged = !string.Equals(oldDbPath, newDbPath, StringComparison.OrdinalIgnoreCase);
        bool themeChanged = !string.Equals(_original.Theme, theme, StringComparison.OrdinalIgnoreCase);

        // todo 17 主题扩展：收集透明度 / 背景图 / 填充方式 / 裁剪（裁剪在裁剪框拖拽时已写入
        // _data.BackgroundCrop，cover 的 offset/zoom 在预览交互时已写入 _data），任一变化 →
        // 保存后自动重启生效。
        var opacity = OpacitySlider.Value / 100.0;
        var bgImage = NormalizeBgPath(BgImageBox.Text);
        var fit = FitFromIndex(BgFitBox.SelectedIndex);
        bool cardChanged = Math.Abs(_original.CardOpacity - opacity) > 1e-6
            || !string.Equals(_original.BackgroundImagePath ?? string.Empty, bgImage ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_original.BackgroundFit, fit, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_original.BackgroundCrop, _data.BackgroundCrop, StringComparison.OrdinalIgnoreCase)
            || Math.Abs(_original.BackgroundOffsetX - _data.BackgroundOffsetX) > 1e-6   // todo 24
            || Math.Abs(_original.BackgroundOffsetY - _data.BackgroundOffsetY) > 1e-6   // todo 24
            || Math.Abs(_original.BackgroundZoom - _data.BackgroundZoom) > 1e-6;        // todo 24

        // 数据库路径可写性校验（todo 15 失败路径）：新路径必须先能建目录+建表，
        // 否则提示且不切换（绝不保存一个会让下次启动崩溃的路径）。
        if (dbPathChanged && newDbPath is not null)
        {
            try
            {
                _ = new EntryStore(newDbPath);   // 构造 = CreateDirectory + 打开建表，即完整可写性探测
            }
            catch (Exception)
            {
                ShowToast("数据库路径不可用（目录不可写），未保存");
                return;
            }
        }

        _data.Hotkey = hotkey;
        _data.DbPath = newDbPath;
        _data.Theme = theme;
        _data.AutoStart = AutoStartBox.IsChecked == true;
        _data.WindowLocked = LockedBox.IsChecked == true;
        _data.AutoCollapse = AutoCollapseBox.IsChecked == true;
        _data.WidgetTitle = title;
        _data.CardOpacity = opacity;
        _data.BackgroundImagePath = bgImage;
        _data.BackgroundFit = fit;

        // 开机自启与托盘菜单双入口一致：立即写/删注册表 Run 值（下次启动 Ensure 幂等）。
        if (_data.AutoStart != _original.AutoStart)
        {
            AutoStart.Ensure(_data.AutoStart);
        }

        try
        {
            _settingsService.Save(_data);
        }
        catch (Exception ex)
        {
            ShowToast($"保存失败：{ex.Message}");
            return;
        }

        if (dbPathChanged || themeChanged || cardChanged)
        {
            // 核心设置变化 → 自动重启（先启动新进程、释放 Mutex、再退出，见 App.RestartForSettingsChange）。
            if (Application.Current is App app && app.RestartForSettingsChange())
            {
                return;   // 应用正在重启，窗口由 Shutdown 关闭
            }
            // 启动新进程失败：回滚设置并提示（绝不进入"保存了新值但进程未重启"的半生效态）。
            try
            {
                _settingsService.Save(_original);
            }
            catch
            {
                // 回滚失败时也提示（极端磁盘故障）。
            }
            ShowToast("重启失败，设置已回滚");
            return;
        }

        ShowToast("已保存（部分设置下次启动生效）");
    }

    /// <summary>规范化背景图路径输入：空白/null = null（无背景图，渐变兜底）。</summary>
    private static string? NormalizeBgPath(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>填充方式下拉索引 → 设置值（fill/fit/center/tile/cover）。</summary>
    private static string FitFromIndex(int index) => index switch
    {
        1 => "fit",
        2 => "center",
        3 => "tile",
        4 => "cover",
        _ => "fill",
    };

    /// <summary>规范化数据库路径输入：空白/null = null（默认库）。</summary>
    private static string? NormalizeDbPath(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // ---------------- 备份（todo 34 可靠性B） ----------------

    /// <summary>
    /// 立即备份：轮转副本 + 写 LastBackupAt 到 settings。成功 → 更新显示 + Toast"已备份"；
    /// 失败 → Toast 错误（绝不崩溃）。同步 _data.LastBackupAt，防止随后的"保存"用
    /// 构造期的旧快照覆盖掉刚写入的 lastBackupAt。
    /// </summary>
    private void OnBackupNowClick(object sender, RoutedEventArgs e)
    {
        var (ok, time) = BackupService.BackupNow(_settingsService);
        if (ok && time is not null)
        {
            _data.LastBackupAt = time;
            BackupInfoText.Text = $"上次备份：{time:yyyy-MM-dd HH:mm}";
            RefreshBackupList();
            ShowToast("已备份");
            return;
        }
        ShowToast("备份失败（磁盘/权限）");
    }

    /// <summary>刷新轮转备份下拉列表（新→旧）；没有任何备份时禁用"恢复选中"。</summary>
    private void RefreshBackupList()
    {
        var items = BackupService.ListBackups();
        BackupCombo.ItemsSource = items;
        BackupCombo.IsEnabled = items.Count > 0;
        RestoreBackupButton.IsEnabled = items.Count > 0;
        BackupCombo.SelectedIndex = items.Count > 0 ? 0 : -1;
    }

    private void OnBackupRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshBackupList();
        ShowToast(BackupCombo.Items.Count > 0
            ? $"备份列表已刷新（{BackupCombo.Items.Count} 份）"
            : "暂无可用备份");
    }

    /// <summary>切换选中备份 → 取消"确认恢复"待定态（避免对另一份备份误确认）。</summary>
    private void OnBackupSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetRestoreConfirmation();
    }

    /// <summary>重置恢复按钮的二次确认态。</summary>
    private void ResetRestoreConfirmation()
    {
        _restoreConfirmTimer?.Stop();
        _restoreConfirmPending = false;
        RestoreBackupButton.Content = "恢复选中";
    }

    /// <summary>
    /// 恢复选中备份（两步确认，防误点）：第一次点击只进入"确认恢复？"态（5 秒内有效），
    /// 第二次才真正执行。BackupService 先校验备份库健康、再把当前库快照为
    /// worklog.db.pre-restore-* 后覆盖；成功后自动重启，失败则提示手动重启。
    /// 恢复失败绝不动当前数据。
    /// </summary>
    private void OnBackupRestoreClick(object sender, RoutedEventArgs e)
    {
        if (BackupCombo.SelectedItem is not BackupService.BackupInfo info)
        {
            ShowToast("请先选择一个备份");
            return;
        }
        if (!_restoreConfirmPending)
        {
            _restoreConfirmPending = true;
            RestoreBackupButton.Content = "确认恢复？";
            _restoreConfirmTimer?.Stop();
            _restoreConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _restoreConfirmTimer.Tick += (_, _) =>
            {
                ResetRestoreConfirmation();
            };
            _restoreConfirmTimer.Start();
            ShowToast("再次点击确认恢复（会覆盖当前库，自动保留恢复前快照）");
            return;
        }

        ResetRestoreConfirmation();
        var dbPath = _settingsService.Load().ResolveDbPath();
        if (!BackupService.Restore(info.Path, dbPath, out var safety))
        {
            ShowToast("恢复失败（备份无效或文件被占用），当前数据未改动");
            return;
        }

        RefreshBackupList();
        if (Application.Current is App app && app.RestartForSettingsChange())
        {
            return;   // 应用正在重启，新进程直接加载恢复后的库
        }
        var hint = safety is null ? string.Empty : $"，恢复前快照：{Path.GetFileName(safety)}";
        ShowToast($"已恢复 {info.Name}{hint}，请手动重启应用");
    }

    /// <summary>
    /// 导出：SaveFileDialog 选择位置（占位文件名，取所在目录为目标目录）→ 复制
    /// worklog.db + settings.json 两文件。成功 → Toast"已导出到：{path}"；取消无副作用；
    /// 失败 → Toast 错误（不崩溃）。
    /// </summary>
    private void OnBackupExportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择导出位置（将复制 worklog.db 与 settings.json）",
            FileName = "WorkLogBackup",   // 占位文件名：实际取所在目录为目标目录
            Filter = "所有文件 (*.*)|*.*",
            AddExtension = false,
            OverwritePrompt = false,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;   // 取消：无副作用
        }
        string dir = Path.GetDirectoryName(dialog.FileName) ?? dialog.FileName;
        var dbPath = _settingsService.Load().ResolveDbPath();
        if (BackupService.ExportTo(dir, dbPath, SettingsService.DefaultPath))
        {
            ShowToast($"已导出到：{dir}");
            return;
        }
        ShowToast("导出失败（目录不可写）");
    }

    // ---------------- 自绘提示 Toast（非原生对话框） ----------------

    private void ShowToast(string message)
    {
        SettingsToastText.Text = message;
        SettingsToast.Visibility = Visibility.Visible;
        SettingsToast.Opacity = 0;
        SettingsToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
            {
                FillBehavior = FillBehavior.HoldEnd,
            };
            anim.Completed += (_, _) => SettingsToast.Visibility = Visibility.Collapsed;
            SettingsToast.BeginAnimation(OpacityProperty, anim);
        };
        _toastTimer.Start();
    }

    // ---------------- 动效 / 定位 ----------------

    private void FadeIn()
    {
        Opacity = 0;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
    }

    private void FadeOutAndClose()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
        {
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, anim);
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
        }
    }
}
