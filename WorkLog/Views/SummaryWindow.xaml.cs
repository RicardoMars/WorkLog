using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace WorkLog.Views;

/// <summary>
/// 汇总窗口（todo 7 + todo 14）：本周/按月（任意年/月）/按年（任意年）/按日期/自定义区间
/// 五个 Tab + 按日分组 + 统计行 + 导出 Markdown。
/// 复用 MainWidget 样式常量（圆角卡片、半透明渐变、投影、200ms 淡入）；
/// 数据来自 EntryStore.GetEntries(WeekRange/MonthRange/YearRange/单日/自定义闭区间)，分组口径与
/// MarkdownReport.BuildMarkdown 同源（组头 `M月d日（周X）· n 条`、条目 `HH:mm 内容`）。
/// 公开契约（todo 6 OpenSummary 反射接线）：无参构造 + public string SelectedTab
/// （"week"/"month"/"year"/"date"/"custom"；单例复用与 PositionAnchor 由 MainWidget/TrayService 管理，
/// todo 29：不设 Owner，独立顶层窗口）。
/// </summary>
public partial class SummaryWindow : Window
{
    private const string TabWeek = "week";
    private const string TabMonth = "month";
    private const string TabYear = "year";
    private const string TabDate = "date";
    private const string TabCustom = "custom";

    private readonly EntryStore _store;
    private string _selectedTab = TabWeek;
    private DateTime _selectedDate = DateTime.Today;
    /// <summary>按月 Tab 的月份游标：任意年/月的 1 日 00:00:00（统计行、标题、按日分组、导出都以它为口径）。</summary>
    private DateTime _selectedMonth = MonthRange.FirstDay(DateTime.Today);
    /// <summary>年月选择浮层的年份游标（独立于 _selectedMonth：翻年不立即改数据，点具体月份才生效）。</summary>
    private int _pickerYear = DateTime.Today.Year;
    private List<Entry> _weekEntries = new();
    private List<Entry> _monthEntries = new();
    private List<Entry> _dateEntries = new();
    /// <summary>按年 Tab 的年份游标：任意年的 1 月 1 日（标题/统计/按日分组/导出都以它为准）。</summary>
    private DateTime _selectedYear = YearRange.FirstDay(DateTime.Today);
    /// <summary>按年 Tab 的数据。</summary>
    private List<Entry> _yearEntries = new();
    /// <summary>自定义 Tab 当前生效的闭区间（最近一次成功查询；默认本月 1 日 ~ 今天）。</summary>
    private DateTimeRange _customRange = DateRangeInput.Default(DateTime.Today);
    /// <summary>自定义 Tab 的数据。</summary>
    private List<Entry> _customEntries = new();
    private DispatcherTimer? _toastTimer;

    // ---- 全库搜索 ----
    /// <summary>输入防抖定时器（250ms；Enter 立即搜索）。</summary>
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    /// <summary>当前搜索关键字（仅搜索激活时有意义）。</summary>
    private string _searchKeyword = string.Empty;
    /// <summary>是否处于搜索态（搜索态隐藏 Tab，复制/导出使用搜索结果）。</summary>
    private bool _searchActive;
    private List<Entry> _searchEntries = new();
    /// <summary>各正文视图最近一次构建的"段落 → 条目"映射：双击正文行据此定位要编辑哪条。</summary>
    private readonly Dictionary<FlowDocumentScrollViewer, Dictionary<Paragraph, Entry>> _docEntryMaps = new();
    /// <summary>当前正在浮层中编辑的条目（null = 浮层关闭）。</summary>
    private Entry? _editingEntry;
    /// <summary>双击正文后等待 MouseUp 再读取选区（双击选区在 Down 内部处理后才更新）。</summary>
    private FlowDocumentScrollViewer? _pendingDocDoubleClick;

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

        // 年月选择浮层贴住「月份标题」按钮：ElementName 绑定在 Tab 内容尚未可视化时不可靠，
        // 这里直接赋值（浮层只在「按月」页签可见时才会被点击，此时目标已存在）。
        MonthPickerPopup.PlacementTarget = MonthNavButton;

        // 自定义区间默认值：本月 1 日 ~ 今天（首次切到该页签就有内容可看，直接可导出）。
        var defaultRange = DateRangeInput.Default(DateTime.Today);
        CustomStartBox.Text = defaultRange.Start.ToString("yyyy-MM-dd");
        CustomEndBox.Text = defaultRange.End.ToString("yyyy-MM-dd");

        // 搜索防抖：输入停顿 250ms 后查询（避免逐键查库）；Enter 走 OnSearchBoxKeyDown 立即查询。
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            RunSearch();
        };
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
            // 窗口实例被复用（托盘/便签再次打开）：先退出上次残留的搜索态，
            // 否则会继续显示旧搜索结果而不是用户请求的 Tab。
            if (_searchActive)
            {
                SearchBox.Clear();
            }
            var tab = value switch
            {
                TabMonth => TabMonth,
                TabYear => TabYear,
                TabDate => TabDate,
                TabCustom => TabCustom,
                _ => TabWeek,
            };
            // 外部请求「本月汇总」（便签按钮/托盘菜单）语义固定为当前月：每次请求都把月份
            // 游标拨回本月；窗口内自己 ◀/▶ 翻月份只改 _selectedMonth，不经过这里。
            if (tab == TabMonth)
            {
                _selectedMonth = MonthRange.FirstDay(DateTime.Today);
            }
            if (tab == TabYear)
            {
                _selectedYear = YearRange.FirstDay(DateTime.Today);
            }
            if (_selectedTab != tab)
            {
                _selectedTab = tab;
                if (MainTabs is not null)
                {
                    // 触发 SelectionChanged → 刷新对应 Tab（顺序见 XAML：周/月/年/日/自定义）
                    MainTabs.SelectedIndex = TabIndexOf(tab);
                }
            }
            else if (MainTabs is not null)
            {
                RefreshCurrent();
            }
        }
    }

    /// <summary>Tab 字符串 → TabControl 索引（必须与 XAML 中 TabItem 定义顺序一致）。</summary>
    private static int TabIndexOf(string tab) => tab switch
    {
        TabMonth => 1,
        TabYear => 2,
        TabDate => 3,
        TabCustom => 4,
        _ => 0,
    };

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 窗口已可见时 SelectedTab 可能先于 Show 被设置（防御），按需选 Tab 并刷新。
        var index = TabIndexOf(_selectedTab);
        if (MainTabs.SelectedIndex != index)
        {
            MainTabs.SelectedIndex = index;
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

    /// <summary>Esc 分层处理：先取消编辑浮层 → 再清除搜索 → 都没有才关闭窗口；Ctrl+F 聚焦搜索。</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // 弹层按"自上而下"顺序关闭：年月选择浮层 → 历史编辑浮层 → 搜索 → 窗口。
            if (MonthPickerPopup.IsOpen)
            {
                e.Handled = true;
                MonthPickerPopup.IsOpen = false;
                return;
            }
            if (_editingEntry is not null)
            {
                e.Handled = true;
                CloseHistoryEditor();
                return;
            }
            if (_searchActive)
            {
                e.Handled = true;
                SearchBox.Clear();
                return;
            }
            e.Handled = true;
            FadeOutAndClose();
        }
        else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0
                 && _editingEntry is null)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => FadeOutAndClose();

    // ---------------- 全库搜索（跨周/月/全部历史） ----------------

    /// <summary>输入变化 → 重置防抖；清空则立即退出搜索态（恢复原 Tab）。</summary>
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            if (_searchActive)
            {
                ExitSearchMode();
            }
            return;
        }
        _searchTimer.Start();
    }

    /// <summary>搜索框内 Enter 立即查询；Esc 清除搜索（不关闭窗口）。</summary>
    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _searchTimer.Stop();
            RunSearch();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SearchBox.Clear();
        }
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e) => SearchBox.Clear();

    /// <summary>
    /// 执行搜索：隐藏 Tab、显示结果面板，组头带年份（搜索结果可跨年）。
    /// 无结果时显示空态提示；结果同时供复制/导出使用。
    /// </summary>
    private void RunSearch()
    {
        var keyword = (SearchBox.Text ?? string.Empty).Trim();
        if (keyword.Length == 0)
        {
            ExitSearchMode();
            return;
        }
        _searchKeyword = keyword;
        _searchActive = true;
        _searchEntries = _store.SearchEntries(keyword);

        MainTabs.Visibility = Visibility.Collapsed;
        SearchPanel.Visibility = Visibility.Visible;
        SearchStatsText.Text = $"找到 {_searchEntries.Count} 条";

        bool empty = _searchEntries.Count == 0;
        SearchEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchDocViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Text = $"🔍 搜索：{keyword}";
        BuildDocument(SearchDocViewer, _searchEntries, includeYear: true);
    }

    /// <summary>退出搜索态：恢复 Tab 与对应 Tab 的标题/统计/正文。</summary>
    private void ExitSearchMode()
    {
        _searchTimer.Stop();
        _searchActive = false;
        _searchKeyword = string.Empty;
        _searchEntries = new List<Entry>();
        SearchPanel.Visibility = Visibility.Collapsed;
        MainTabs.Visibility = Visibility.Visible;
        RefreshCurrent();
    }

    // ---------------- 数据刷新（切换 Tab 时刷新） ----------------

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedTab = MainTabs.SelectedIndex switch
        {
            1 => TabMonth,
            2 => TabYear,
            3 => TabDate,
            4 => TabCustom,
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
            case TabYear:
                RefreshYear();
                break;
            case TabDate:
                RefreshDate();
                break;
            case TabCustom:
                RefreshCustom();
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
        BuildDocument(WeekDocViewer, _weekEntries);
    }

    /// <summary>
    /// 刷新「按月」Tab：所选月份（默认当前月，可经 ◀/▶ 或年月选择浮层跳到任意历史年/月）
    /// 的闭区间条目 + 月份标题 + 统计行 + 空态。区间口径仍由 MonthRange 提供，与本周/按日期同源。
    /// </summary>
    private void RefreshMonth()
    {
        var range = MonthRange.Get(_selectedMonth);
        _monthEntries = _store.GetEntries(range.Start, range.End);

        MonthNavLabel.Text = MonthRange.Label(_selectedMonth);
        MonthStatsText.Text = $"共 {_monthEntries.Count} 条";
        // 未来月份必然为空：当前月就是上限，翻过去只会误导成"数据丢了"。
        MonthNextButton.IsEnabled = MonthRange.CanAdvance(_selectedMonth, DateTime.Today);
        bool empty = _monthEntries.Count == 0;
        MonthEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        MonthDocViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BuildDocument(MonthDocViewer, _monthEntries);
        TitleText.Text = $"📊 {MonthRange.Label(_selectedMonth)}汇总";
    }

    // ---------------- 月份导航（◀/▶ 与任意年/月选择浮层） ----------------

    private void OnMonthPrevClick(object sender, RoutedEventArgs e) => MoveMonth(-1);

    private void OnMonthNextClick(object sender, RoutedEventArgs e) => MoveMonth(1);

    /// <summary>翻月份：向未来必须仍在当前月之前（当前月即上限，不翻进空月）。</summary>
    private void MoveMonth(int delta)
    {
        if (delta > 0 && !MonthRange.CanAdvance(_selectedMonth, DateTime.Today))
        {
            return;
        }
        _selectedMonth = MonthRange.Shift(_selectedMonth, delta);
        RefreshMonth();
    }

    /// <summary>点月份标题 → 打开年月选择浮层（年份游标从当前查看的月份开始）。</summary>
    private void OnMonthNavClick(object sender, RoutedEventArgs e)
    {
        _pickerYear = _selectedMonth.Year;
        RebuildMonthPicker();
        MonthPickerPopup.IsOpen = true;
    }

    private void OnPickerYearPrevClick(object sender, RoutedEventArgs e)
    {
        if (_pickerYear > DateTime.MinValue.Year)
        {
            _pickerYear--;
            RebuildMonthPicker();
        }
    }

    private void OnPickerYearNextClick(object sender, RoutedEventArgs e)
    {
        // 未来年份整年都没有数据：不能翻过今年（具体月份另有"当前月"逐个禁用）。
        if (_pickerYear < DateTime.Today.Year)
        {
            _pickerYear++;
            RebuildMonthPicker();
        }
    }

    private void OnPickerMonthClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int month })
        {
            return;
        }
        SelectMonth(new DateTime(_pickerYear, month, 1));
        MonthPickerPopup.IsOpen = false;
    }

    private void OnPickerThisMonthClick(object sender, RoutedEventArgs e)
    {
        SelectMonth(MonthRange.FirstDay(DateTime.Today));
        MonthPickerPopup.IsOpen = false;
    }

    /// <summary>落到选定月份并刷新（浮层只在「按月」页签可见，搜索态守卫是防御性的）。</summary>
    private void SelectMonth(DateTime month)
    {
        _selectedMonth = MonthRange.FirstDay(month);
        if (_searchActive)
        {
            SearchBox.Clear();
        }
        RefreshMonth();
    }

    /// <summary>
    /// 重建年月选择浮层：12 个月按钮由代码生成（而不是在 XAML 里复制 12 份），未来月份禁用、
    /// 当前查看的月份用强调色标出；样式沿用 App.xaml 的隐式 Button 样式。
    /// </summary>
    private void RebuildMonthPicker()
    {
        PickerYearText.Text = $"{_pickerYear}年";
        PickerYearNextButton.IsEnabled = _pickerYear < DateTime.Today.Year;

        PickerMonthGrid.Children.Clear();
        var todayMonth = MonthRange.FirstDay(DateTime.Today);
        var currentMonth = MonthRange.FirstDay(_selectedMonth);
        var accent = (Brush)FindResource("AccentBrush");
        var fontSize = (double)FindResource("FontSizeSmall");
        for (int month = 1; month <= 12; month++)
        {
            var cell = new DateTime(_pickerYear, month, 1);
            var button = new Button
            {
                Content = $"{month}月",
                Tag = month,
                Height = 30,
                Margin = new Thickness(2),
                Padding = new Thickness(0),
                FontSize = fontSize,
                IsEnabled = cell <= todayMonth,
            };
            if (cell == currentMonth)
            {
                button.Background = accent;
            }
            AutomationProperties.SetAutomationId(button, $"BtnPickerMonth{month:00}");
            button.Click += OnPickerMonthClick;
            PickerMonthGrid.Children.Add(button);
        }
    }

    /// <summary>
    /// 刷新「按年」Tab：所选年份（默认今年，可经 ◀/▶ 翻任意历史年）的闭区间条目 +
    /// 年份标题 + 统计行 + 空态。组头带年份（跨年不歧义），导出口径与按月同源。
    /// </summary>
    private void RefreshYear()
    {
        var range = YearRange.Get(_selectedYear);
        _yearEntries = _store.GetEntries(range.Start, range.End);

        YearNavLabel.Text = YearRange.Label(_selectedYear);
        YearStatsText.Text = $"共 {_yearEntries.Count} 条";
        // 未来年份必然为空：当前年就是上限，翻过去只会误导成"数据丢了"。
        YearNextButton.IsEnabled = YearRange.CanAdvance(_selectedYear, DateTime.Today);
        bool empty = _yearEntries.Count == 0;
        YearEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        YearDocViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BuildDocument(YearDocViewer, _yearEntries, includeYear: true);
        TitleText.Text = $"📊 {YearRange.Label(_selectedYear)}汇总";
    }

    // ---------------- 年份导航（◀/▶ 任意年） ----------------

    private void OnYearPrevClick(object sender, RoutedEventArgs e) => MoveYear(-1);

    private void OnYearNextClick(object sender, RoutedEventArgs e) => MoveYear(1);

    /// <summary>翻年份：向未来必须仍在当前年之前（当前年即上限，不翻进空年）。</summary>
    private void MoveYear(int delta)
    {
        if (delta > 0 && !YearRange.CanAdvance(_selectedYear, DateTime.Today))
        {
            return;
        }
        _selectedYear = YearRange.Shift(_selectedYear, delta);
        RefreshYear();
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
        _dateEntries = _store.GetEntries(dayStart, dayEnd);

        DateNavLabel.Text = $"{_selectedDate.Month}月{_selectedDate.Day}日 周{WeekdayCn(_selectedDate.DayOfWeek)}";
        DateStatsText.Text = $"共 {_dateEntries.Count} 条";
        DateNextButton.IsEnabled = _selectedDate < DateTime.Today;
        DateEmptyHint.Visibility = _dateEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DateDocViewer.Visibility = _dateEntries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BuildDocument(DateDocViewer, _dateEntries);
        TitleText.Text = $"📊 {DateNavLabel.Text}";
    }

    // ---------------- 自定义区间（任意开始/结束日期，结束日含当天） ----------------

    private void OnCustomQueryClick(object sender, RoutedEventArgs e) => RunCustomQuery();

    /// <summary>日期框内 Enter = 立即查询（与「查询」按钮同一路径）。</summary>
    private void OnCustomDateBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }
        e.Handled = true;
        RunCustomQuery();
    }

    /// <summary>解析起止日期并刷新；格式/顺序错误用自绘 Toast 提示，不弹原生对话框。</summary>
    private void RunCustomQuery()
    {
        if (!DateRangeInput.TryParse(CustomStartBox.Text, CustomEndBox.Text, out var range, out var error))
        {
            ShowToast(error);
            return;
        }
        _customRange = range;
        RefreshCustom();
    }

    /// <summary>
    /// 刷新「自定义」Tab：最近一次成功查询的闭区间条目（结束日含当天 23:59:59.999）+
    /// 统计行 + 空态；组头带年份（区间可能跨年）。查询失败不会改动当前展示的数据。
    /// </summary>
    private void RefreshCustom()
    {
        _customEntries = _store.GetEntries(_customRange.Start, _customRange.End);
        var label = $"{_customRange.Start:yyyy-MM-dd} ~ {_customRange.End:yyyy-MM-dd}";
        CustomStatsText.Text = $"共 {_customEntries.Count} 条";
        bool empty = _customEntries.Count == 0;
        CustomEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        CustomDocViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BuildDocument(CustomDocViewer, _customEntries, includeYear: true);
        TitleText.Text = $"📊 {label}";
    }

    /// <summary>
    /// 按日分组渲染为 FlowDocument（与 MarkdownReport 同源口径）：日期升序、日内时间升序；
    /// 组头 `M月d日（周X）· n 条`（搜索结果 includeYear=true 带年份，跨年不歧义），
    /// 条目 `HH:mm 内容`。FlowDocumentScrollViewer 原生支持鼠标拖选 + Ctrl+C（可只复制
    /// 片段），比 TextBlock 列表更符合"不导出也能复制"的诉求；不设置 ColumnWidth/PageWidth，
    /// 默认按视口宽度单列连续排版。构建时记录 段落→条目 映射，供双击进入编辑。
    /// </summary>
    private void BuildDocument(
        FlowDocumentScrollViewer viewer, IEnumerable<Entry> entries, bool includeYear = false)
    {
        var primary = (Brush)FindResource("TextPrimaryBrush");
        var secondary = (Brush)FindResource("TextSecondaryBrush");
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = (FontFamily)FindResource("AppFontFamily"),
            FontSize = (double)FindResource("FontSizeBody"),
            Foreground = primary,
        };
        var map = new Dictionary<Paragraph, Entry>();

        foreach (var day in entries.OrderBy(e => e.Timestamp).GroupBy(e => e.Timestamp.Date))
        {
            var header = includeYear
                ? $"{day.Key:yyyy年M月d日}（周{WeekdayCn(day.Key.DayOfWeek)}）· {day.Count()} 条"
                : $"{day.Key.Month}月{day.Key.Day}日（周{WeekdayCn(day.Key.DayOfWeek)}）· {day.Count()} 条";
            doc.Blocks.Add(new Paragraph(new Run(header))
            {
                Foreground = primary,
                FontWeight = FontWeights.SemiBold,
                FontSize = (double)FindResource("FontSizeSmall"),
                Margin = new Thickness(0, 8, 0, 2),
            });
            foreach (var entry in day)
            {
                var row = new Paragraph
                {
                    Margin = new Thickness(0, 1, 0, 1),
                };
                map[row] = entry;
                row.Inlines.Add(new Run(entry.Timestamp.ToString("HH:mm"))
                {
                    Foreground = secondary,
                });
                row.Inlines.Add(new Run(" " + entry.Content)
                {
                    Foreground = primary,
                });
                doc.Blocks.Add(row);
            }
        }

        _docEntryMaps[viewer] = map;
        viewer.Document = doc;
    }

    // ---------------- 历史条目编辑（双击正文行 → 浮层，Enter 保存 / Esc 取消） ----------------

    /// <summary>双击正文中的条目行 → 打开编辑浮层（组头/空白处双击无操作）。
    /// FlowDocument 没有公开的坐标命中接口，改用双击产生的选区；选区的词选择由内部
    /// 视图在 MouseDown 处理，故这里只登记，等 MouseUp（选区已就绪）再定位段落。</summary>
    private void OnDocMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FlowDocumentScrollViewer viewer)
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            _pendingDocDoubleClick = viewer;
        }
        else
        {
            // 单击（含双击序列的第一次）：作废上一条未配对的双击标记，
            // 避免在文档外松开鼠标后，下一次普通点击误开编辑浮层。
            _pendingDocDoubleClick = null;
        }
    }

    private void OnDocMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingDocDoubleClick is not { } viewer || sender is not FlowDocumentScrollViewer upViewer
            || !ReferenceEquals(viewer, upViewer))
        {
            return;
        }
        _pendingDocDoubleClick = null;
        TryOpenHistoryEditorFromSelection(viewer);
        // 兜底：个别时序下选区在 Up 之后才落定，Background 优先级再试一次（幂等）。
        viewer.Dispatcher.BeginInvoke(DispatcherPriority.Background,
            () => TryOpenHistoryEditorFromSelection(viewer));
    }

    /// <summary>用当前选区所在段落定位条目；组头/空白/无选区时静默返回。</summary>
    private void TryOpenHistoryEditorFromSelection(FlowDocumentScrollViewer viewer)
    {
        if (_editingEntry is not null)
        {
            return;
        }
        if (!_docEntryMaps.TryGetValue(viewer, out var map))
        {
            return;
        }
        var paragraph = viewer.Selection?.Start?.Paragraph;
        if (paragraph is null || !map.TryGetValue(paragraph, out var entry))
        {
            return;
        }
        OpenHistoryEditor(entry);
    }

    private void OpenHistoryEditor(Entry entry)
    {
        _editingEntry = entry;
        HistoryEditBox.Text = entry.Content;
        HistoryEditLayer.Visibility = Visibility.Visible;
        // 浮层从 Collapsed 变可见后布局完成才能聚焦：Input 优先级足够。
        // 显式 Activate + Keyboard.Focus：双击/自动唤起时窗口可能未处于激活态，
        // 仅 Control.Focus() 会失败，导致后续输入落到文档选区而不是编辑框。
        HistoryEditBox.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            Activate();
            HistoryEditBox.Focus();
            Keyboard.Focus(HistoryEditBox);
            HistoryEditBox.SelectAll();
        });
    }

    /// <summary>Enter（无 Shift）保存；Shift+Enter 交给 TextBox 插入换行；Esc 由窗口层取消。</summary>
    private void OnHistoryEditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            return;
        }
        e.Handled = true;
        CommitHistoryEdit();
    }

    private void OnHistoryEditSaveClick(object sender, RoutedEventArgs e) => CommitHistoryEdit();

    private void OnHistoryEditCancelClick(object sender, RoutedEventArgs e) => CloseHistoryEditor();

    /// <summary>
    /// 保存历史编辑：trim 后为空视为误操作（保留浮层并提示，不删除条目）；更新失败时
    /// 保留浮层让用户复制内容后重试；成功后关闭浮层、刷新当前视图（搜索/年份分组保持）
    /// 并同步便签今日列表（若正在编辑的条目属于今天）。
    /// </summary>
    private void CommitHistoryEdit()
    {
        if (_editingEntry is not { } entry)
        {
            return;
        }
        var text = HistoryEditBox.Text.Trim();
        if (text.Length == 0)
        {
            ShowToast("内容不能为空（未保存）");
            return;
        }
        if (!_store.UpdateEntry(entry.Id, text))
        {
            ShowToast("保存失败，请重试");
            return;
        }

        CloseHistoryEditor();
        if (_searchActive)
        {
            RunSearch();
        }
        else
        {
            RefreshCurrent();
        }
        // WPF + WinForms 双启用：Application 类型有二义性，显式限定 System.Windows。
        (System.Windows.Application.Current.MainWindow as MainWidget)?.RefreshFromStore();
        ShowToast("已保存");
    }

    private void CloseHistoryEditor()
    {
        _editingEntry = null;
        HistoryEditLayer.Visibility = Visibility.Collapsed;
    }

    private static string WeekdayCn(DayOfWeek dow) => "日一二三四五六日"[(int)dow].ToString();

    // ---------------- 复制 / 导出（共用同一报告源，按当前 Tab 生成） ----------------

    /// <summary>
    /// 当前 Tab 的报告源：Markdown（导出）与纯文本（复制）同源生成，避免两种输出口径漂移。
    /// 按日期 Tab 导出所选日期（旧实现 else 分支落到"本周"，是既有缺陷）。
    /// </summary>
    private (string Markdown, string PlainText, string DefaultName, int Count) BuildCurrentReport()
    {
        // 搜索态：复制/导出跟随搜索结果（而不是背后未显示的 Tab）。
        if (_searchActive)
        {
            var searchTitle = $"搜索「{_searchKeyword}」";
            return (
                MarkdownReport.BuildMarkdown(_searchEntries, searchTitle, "", includeYear: true),
                MarkdownReport.BuildPlainText(_searchEntries, searchTitle, "", includeYear: true),
                $"工作日志-搜索-{DateTime.Now:yyyyMMdd-HHmmss}.md",
                _searchEntries.Count);
        }

        var now = DateTime.Now;
        switch (_selectedTab)
        {
            case TabMonth:
            {
                // 导出跟随「按月」页签当前查看的月份（可为任意历史年/月）。
                var title = $"{MonthRange.Label(_selectedMonth)}工作日志";
                return (
                    MarkdownReport.BuildMarkdown(_monthEntries, title, ""),
                    MarkdownReport.BuildPlainText(_monthEntries, title, ""),
                    $"工作日志-{MonthRange.FileStamp(_selectedMonth)}.md",
                    _monthEntries.Count);
            }
            case TabYear:
            {
                // 按年导出：标题与文件名都是整年（组头带年份，跨年不歧义）。
                var title = $"{YearRange.Label(_selectedYear)}工作日志";
                return (
                    MarkdownReport.BuildMarkdown(_yearEntries, title, "", includeYear: true),
                    MarkdownReport.BuildPlainText(_yearEntries, title, "", includeYear: true),
                    $"工作日志-{YearRange.FileStamp(_selectedYear)}.md",
                    _yearEntries.Count);
            }
            case TabCustom:
            {
                // 自定义区间：标题带起止日期；文件名同样用起止日期，跨月/跨年都不会重名。
                var label = $"（{_customRange.Start:yyyy-MM-dd} ~ {_customRange.End:yyyy-MM-dd}）";
                const string title = "工作日志";
                return (
                    MarkdownReport.BuildMarkdown(_customEntries, title, label, includeYear: true),
                    MarkdownReport.BuildPlainText(_customEntries, title, label, includeYear: true),
                    $"工作日志-{_customRange.Start:yyyy-MM-dd}_{_customRange.End:yyyy-MM-dd}.md",
                    _customEntries.Count);
            }
            case TabDate:
            {
                var title = $"{_selectedDate:yyyy年M月d日}工作日志";
                return (
                    MarkdownReport.BuildMarkdown(_dateEntries, title, ""),
                    MarkdownReport.BuildPlainText(_dateEntries, title, ""),
                    $"工作日志-{_selectedDate:yyyy-MM-dd}.md",
                    _dateEntries.Count);
            }
            default:
            {
                var range = WeekRange.Get(now);
                const string title = "本周工作日志";
                var label = $"（{range.Start:yyyy-MM-dd} ~ {range.End:yyyy-MM-dd}）";
                return (
                    MarkdownReport.BuildMarkdown(_weekEntries, title, label),
                    MarkdownReport.BuildPlainText(_weekEntries, title, label),
                    "工作日志-本周.md",
                    _weekEntries.Count);
            }
        }
    }

    /// <summary>复制当前页内容（纯文本，可直接粘贴）。剪贴板可能被其他进程占用：
    /// SetText 失败自绘提示，绝不崩溃（与导出的失败处理同一语义）。</summary>
    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var (_, plainText, _, count) = BuildCurrentReport();
        try
        {
            // WPF + WinForms 双启用：Clipboard 类型有二义性，显式限定 System.Windows。
            System.Windows.Clipboard.SetText(plainText);
            ShowToast($"已复制当前页内容（{count} 条）");
        }
        catch (Exception)
        {
            ShowToast("复制失败，请重试");
        }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var (markdown, _, defaultName, _) = BuildCurrentReport();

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
