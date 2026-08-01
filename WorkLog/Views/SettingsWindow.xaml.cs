using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WorkLog.Services;
// WPF + WinForms 双启用：以下类型与 WinForms 同名，按项目约定用 using 别名消歧。
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brush = System.Windows.Media.Brush;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace WorkLog.Views;

/// <summary>
/// 设置中心（todo 15）：数据库文件路径（核心，切换后自动重启生效）/ 全局热键 /
/// 开机自启 / 默认锁定 / 主题 / 自动收缩 / 标题。复用卡片风格（圆角/半透明/投影/淡入）。
/// 保存规则：DbPath/Theme 变化 → 保存后自动重启（先启动新进程再释放 Mutex，避免
/// 新进程抢不到单实例锁）；其余设置下次启动生效（自绘 Toast 提示，无原生 MessageBox）。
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
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 打开即聚焦路径框并全选：自动化（smoke）可直接键入新路径覆盖旧值。
        DbPathBox.Focus();
        DbPathBox.SelectAll();
        FadeIn();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 级联偏移（todo 16）：打开位置 = Owner + Step*_active，不再与汇总窗口完全重叠
        // （WindowStartupLocation 已改 Manual；OnClosed 配 Release 递减计数）。
        if (Owner is not null)
        {
            var (x, y) = WindowCascade.Next(Owner, Width, Height);
            Left = x;
            Top = y;
        }
        // 丙烯酸 best-effort（与 MainWidget/SummaryWindow 同路径）；浅色主题下
        // App.xaml 的 AcrylicTintBrush 已被覆盖为浅色 tint，这里 FindResource 取到的是当前主题值。
        var hwnd = new WindowInteropHelper(this).Handle;
        bool acrylic = Dwm.TryEnableAcrylic(hwnd);
        if (acrylic)
        {
            CardBorder.Background = (Brush)FindResource("AcrylicTintBrush");
        }
        AutomationProperties.SetHelpText(this, acrylic ? "acrylic:1" : "acrylic:0");

        // 级联位置已钳制进工作区；此兜底保证任何情况下窗口完整在屏内。
        ClampToWorkArea();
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

    private void OnCloseClick(object sender, RoutedEventArgs e) => FadeOutAndClose();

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

        if (dbPathChanged || themeChanged)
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

    /// <summary>规范化数据库路径输入：空白/null = null（默认库）。</summary>
    private static string? NormalizeDbPath(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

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
