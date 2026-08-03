using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WorkLog.Models;
using WorkLog.Services;
// WPF + WinForms 双启用：以下类型与 WinForms 同名，按项目约定用 using 别名消歧。
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brush = System.Windows.Media.Brush;
using Panel = System.Windows.Controls.Panel;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace WorkLog.Views;

/// <summary>
/// 汇总窗口（todo 7 + todo 14）：本周/本月/按日期 Tab + 按日分组 + 统计行 + 导出 Markdown。
/// 复用 MainWidget 样式常量（圆角卡片、半透明渐变、投影、200ms 淡入）；
/// 数据来自 EntryStore.GetEntries(WeekRange/MonthRange/单日闭区间)，分组口径与
/// MarkdownReport.BuildMarkdown 同源（组头 `M月d日（周X）· n 条`、条目 `HH:mm 内容`）。
/// 公开契约（todo 6 OpenSummary 反射接线）：无参构造 + public string SelectedTab
/// （"week"/"month"/"date"；单例复用与 PositionAnchor 由 MainWidget/TrayService 管理，
/// todo 29：不设 Owner，独立顶层窗口）。
/// </summary>
public partial class SummaryWindow : Window
{
    private const string TabWeek = "week";
    private const string TabMonth = "month";
    private const string TabDate = "date";

    private readonly EntryStore _store;
    private string _selectedTab = TabWeek;
    private DateTime _selectedDate = DateTime.Today;
    private List<Entry> _weekEntries = new();
    private List<Entry> _monthEntries = new();
    private DispatcherTimer? _toastTimer;

    /// <summary>
    /// 仅用于级联定位的锚窗口（todo 29）：汇总窗口已脱离 Owner 关系（独立顶层窗口，
    /// 不再跟随主窗口 HWND_BOTTOM 钉底被压底），但打开时的级联位置仍以主窗口为基准。
    /// 必须在 Show() 之前设置；不建立任何窗口隶属关系。
    /// </summary>
    public Window? PositionAnchor { get; set; }

    public SummaryWindow()
    {
        InitializeComponent();
        // 数据源：设置中心配置的数据库路径（todo 15；null → 默认 %APPDATA% 库），
        // 与 MainWidget 同一解析，保证两个窗口看到同一份数据；不可用路径回退默认库
        // （与 MainWidget 相同兜底，配置错误绝不让汇总窗口打开失败）。
        var settings = new SettingsService().Load();
        try
        {
            _store = new EntryStore(settings.ResolveDbPath());
        }
        catch (Exception)
        {
            _store = new EntryStore(EntryStore.DefaultDbPath());
        }
        // todo 17 多层背景：与 MainWidget 同一入口——底层背景图/渐变 + 中层遮罩。
        CardBackground.Apply(CardImageLayer, CardShadeLayer, settings);
    }

    /// <summary>
    /// 契约：MainWidget.OpenSummary 经反射设置（"week"/"month"/"date"，未识别值回退 "week"）。
    /// 设置即切换 Tab 并刷新数据（同 Tab 重复设置也刷新，保证数据新鲜）。
    /// </summary>
    public string SelectedTab
    {
        get => _selectedTab;
        set
        {
            var tab = value switch
            {
                TabMonth => TabMonth,
                TabDate => TabDate,
                _ => TabWeek,
            };
            if (_selectedTab != tab)
            {
                _selectedTab = tab;
                if (MainTabs is not null)
                {
                    // 触发 SelectionChanged → 刷新对应 Tab（Week=0/Month=1/Date=2）
                    MainTabs.SelectedIndex = tab == TabMonth ? 1 : tab == TabDate ? 2 : 0;
                }
            }
            else if (MainTabs is not null)
            {
                RefreshCurrent();
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 窗口已可见时 SelectedTab 可能先于 Show 被设置（防御），按需选 Tab 并刷新。
        if (_selectedTab == TabMonth && MainTabs.SelectedIndex != 1)
        {
            MainTabs.SelectedIndex = 1;
        }
        else if (_selectedTab == TabDate && MainTabs.SelectedIndex != 2)
        {
            MainTabs.SelectedIndex = 2;
        }
        RefreshCurrent();
        FadeIn();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 级联偏移（todo 16）：打开位置 = 锚窗口 + Step*_active，不再与设置窗口完全重叠
        // （WindowStartupLocation 已改 Manual；OnClosed 配 Release 递减计数）。
        // todo 29：只用锚窗口定位，不设 Owner（独立顶层窗口，不受主窗口钉底 z 序牵连）。
        if (PositionAnchor is not null)
        {
            var (x, y) = WindowCascade.Next(PositionAnchor, Width, Height);
            Left = x;
            Top = y;
        }
        // 丙烯酸 best-effort（与 MainWidget 同路径）：生效时以深色 tint 替换渐变背景。
        var hwnd = new WindowInteropHelper(this).Handle;
        bool acrylic = Dwm.TryEnableAcrylic(hwnd);
        if (acrylic)
        {
            CardBorder.Background = (Brush)FindResource("AcrylicTintBrush");
            // todo 17：清空多层背景的两层，避免图/渐变盖住丙烯酸模糊。
            CardBackground.ApplyAcrylic(CardImageLayer, CardShadeLayer);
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

    // ---------------- 数据刷新（切换 Tab 时刷新） ----------------

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedTab = MainTabs.SelectedIndex switch
        {
            1 => TabMonth,
            2 => TabDate,
            _ => TabWeek,
        };
        RefreshCurrent();
    }

    private void RefreshCurrent()
    {
        switch (_selectedTab)
        {
            case TabMonth:
                RefreshMonth();
                break;
            case TabDate:
                RefreshDate();
                break;
            default:
                RefreshWeek();
                break;
        }
    }

    private void RefreshWeek()
    {
        var now = DateTime.Now;
        var range = WeekRange.Get(now);
        _weekEntries = _store.GetEntries(range.Start, range.End);
        WeekStatsText.Text = $"共 {_weekEntries.Count} 条";
        TitleText.Text = "📊 本周汇总";
        BuildGroupList(WeekGroupList, _weekEntries);
    }

    private void RefreshMonth()
    {
        var now = DateTime.Now;
        var range = MonthRange.Get(now);
        _monthEntries = _store.GetEntries(range.Start, range.End);
        MonthStatsText.Text = $"共 {_monthEntries.Count} 条";
        TitleText.Text = "📊 本月汇总";
        BuildGroupList(MonthGroupList, _monthEntries);
    }

    // ---------------- 按日期浏览（todo 14） ----------------

    private void OnDatePrevClick(object sender, RoutedEventArgs e)
    {
        _selectedDate = _selectedDate.AddDays(-1);
        RefreshDate();
    }

    private void OnDateNextClick(object sender, RoutedEventArgs e)
    {
        // 后一天：到"今天"为止不可越过（按钮在今天就已禁用，双保险）。
        if (_selectedDate < DateTime.Today)
        {
            _selectedDate = _selectedDate.AddDays(1);
            RefreshDate();
        }
    }

    /// <summary>
    /// 刷新"按日期"Tab：所选日期 00:00:00 ~ 23:59:59.999 闭区间条目
    /// （与本周/本月同源口径，单日一个分组头）+ 统计行 + 空态 + 日期导航文本。
    /// </summary>
    private void RefreshDate()
    {
        var dayStart = _selectedDate.Date;
        var dayEnd = dayStart.AddDays(1).AddMilliseconds(-1);
        var entries = _store.GetEntries(dayStart, dayEnd);

        DateNavLabel.Text = $"{_selectedDate.Month}月{_selectedDate.Day}日 周{WeekdayCn(_selectedDate.DayOfWeek)}";
        DateStatsText.Text = $"共 {entries.Count} 条";
        DateNextButton.IsEnabled = _selectedDate < DateTime.Today;
        DateEmptyHint.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DateGroupScroll.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BuildGroupList(DateGroupList, entries);
        TitleText.Text = $"📊 {DateNavLabel.Text}";
    }

    /// <summary>
    /// 按日分组渲染（与 MarkdownReport 同源口径）：日期升序、日内时间升序；
    /// 组头 `M月d日（周X）· n 条`，条目 `HH:mm 内容`。
    /// </summary>
    private void BuildGroupList(Panel list, IEnumerable<Entry> entries)
    {
        list.Children.Clear();
        var primary = (Brush)FindResource("TextPrimaryBrush");
        var secondary = (Brush)FindResource("TextSecondaryBrush");

        foreach (var day in entries.OrderBy(e => e.Timestamp).GroupBy(e => e.Timestamp.Date))
        {
            list.Children.Add(new TextBlock
            {
                Text = $"{day.Key.Month}月{day.Key.Day}日（周{WeekdayCn(day.Key.DayOfWeek)}）· {day.Count()} 条",
                Foreground = primary,
                FontWeight = FontWeights.SemiBold,
                FontSize = (double)FindResource("FontSizeSmall"),
                Margin = new Thickness(0, 8, 0, 2),
            });
            foreach (var entry in day)
            {
                var row = new TextBlock
                {
                    Margin = new Thickness(0, 1, 0, 1),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                row.Inlines.Add(new Run(entry.Timestamp.ToString("HH:mm"))
                {
                    Foreground = secondary,
                });
                row.Inlines.Add(new Run(" " + entry.Content));
                list.Children.Add(row);
            }
        }
    }

    private static string WeekdayCn(DayOfWeek dow) => "日一二三四五六日"[(int)dow].ToString();

    // ---------------- 导出 Markdown（SaveFileDialog） ----------------

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        string markdown;
        string defaultName;
        if (_selectedTab == TabMonth)
        {
            markdown = MarkdownReport.BuildMarkdown(
                _monthEntries, $"{now.Year}年{now.Month}月工作日志", "");
            defaultName = $"工作日志-{now:yyyy-MM}.md";
        }
        else
        {
            var range = WeekRange.Get(now);
            markdown = MarkdownReport.BuildMarkdown(
                _weekEntries, "本周工作日志", $"（{range.Start:yyyy-MM-dd} ~ {range.End:yyyy-MM-dd}）");
            defaultName = "工作日志-本周.md";
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出 Markdown",
            Filter = "Markdown 文件|*.md",
            FileName = defaultName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            AddExtension = true,
            DefaultExt = ".md",
        };

        // 取消保存：无任何副作用（不写文件、不提示）。
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, markdown);
            ShowToast($"已导出：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            // 只读目录/文件、磁盘错误等：绝不崩溃，自绘失败提示（非 MessageBox）。
            ShowToast($"导出失败：{ex.Message}");
        }
    }

    // ---------------- 自绘提示 Toast（非原生对话框） ----------------

    private void ShowToast(string message)
    {
        ExportToastText.Text = message;
        ExportToast.Visibility = Visibility.Visible;
        ExportToast.Opacity = 0;
        ExportToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
            {
                FillBehavior = FillBehavior.HoldEnd,
            };
            anim.Completed += (_, _) => ExportToast.Visibility = Visibility.Collapsed;
            ExportToast.BeginAnimation(OpacityProperty, anim);
        };
        _toastTimer.Start();
    }

    // ---------------- 动效 / 定位 ----------------

    /// <summary>200ms Opacity 0->1 淡入（复用 MainWidget 动效规格）。</summary>
    public void FadeIn()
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

    /// <summary>把窗口钳回当前主屏工作区内（Owner 居中在屏幕边缘时防溢出）。</summary>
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
