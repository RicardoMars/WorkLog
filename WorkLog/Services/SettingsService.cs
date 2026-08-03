using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WorkLog.Services;

/// <summary>
/// User settings persisted as JSON at %APPDATA%\WorkLog\settings.json.
/// Contract (Metis F9): hotkey/autostart changes take effect on next launch — no hot reload.
/// </summary>
public sealed class SettingsData
{
    public string Hotkey { get; set; } = "Ctrl+Alt+L";
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool AutoStart { get; set; } = true;
    /// <summary>锁定按钮状态（todo 12）：锁定时便签不可拖动；默认解锁，重启保持。</summary>
    public bool WindowLocked { get; set; } = false;
    /// <summary>数据库文件路径（todo 15 设置中心）；null/空白 = 默认 %APPDATA%\WorkLog\worklog.db。</summary>
    public string? DbPath { get; set; }
    /// <summary>主题（todo 15）："dark" | "light"，默认深色；切换保存后自动重启生效。</summary>
    public string Theme { get; set; } = "dark";
    /// <summary>悬停展开/收起开关（todo 15）：false = 关闭自动收缩，常驻展开。</summary>
    public bool AutoCollapse { get; set; } = true;
    /// <summary>便签标题文本（todo 15）；默认 "📋 工作日志"。</summary>
    public string WidgetTitle { get; set; } = "📋 工作日志";
    /// <summary>卡片不透明度（todo 17 界面美化 B）：0.50~0.95（50%~95%），默认 0.75。
    /// 文字层不随其变化（遮罩层保证可读）；越小越透。</summary>
    public double CardOpacity { get; set; } = 0.75;
    /// <summary>卡片背景图片（todo 17）；null/空白 = 无背景图，用主题渐变兜底。</summary>
    public string? BackgroundImagePath { get; set; }
    /// <summary>背景图填充方式（todo 17）："fill"|"fit"|"center"|"tile"；非法回退 "fill"。</summary>
    public string BackgroundFit { get; set; } = "fill";
    /// <summary>背景图裁剪区（todo 17）：归一化矩形 "x,y,w,h"（各分量 0~1）；解析失败回退 "0,0,1,1"。</summary>
    public string BackgroundCrop { get; set; } = "0,0,1,1";
    /// <summary>背景图 cover 模式水平平移（todo 24）：归一化 -1~1（0=居中；±1=图片该侧
    /// 边缘与取景框边缘对齐——仅当该方向存在溢出时可平移）。默认 0，Load 时钳制。</summary>
    public double BackgroundOffsetX { get; set; } = 0;
    /// <summary>背景图 cover 模式垂直平移（todo 24）：归一化 -1~1（语义同水平）。</summary>
    public double BackgroundOffsetY { get; set; } = 0;
    /// <summary>背景图 cover 模式缩放倍率（todo 24）：≥1（1=刚好等比铺满取景框，即
    /// cover 基准）；放大后超出取景框的部分被裁剪不显示。默认 1，Load 时钳制下限。</summary>
    public double BackgroundZoom { get; set; } = 1.0;
    /// <summary>上次成功备份时间（todo 34 可靠性B）；null = 从未备份。
    /// 由 BackupService 启动自动备份/设置中心"立即备份"写入；Load/Save 天然兼容
    /// （旧 settings.json 无该字段 → 反序列化为 null）。</summary>
    public DateTime? LastBackupAt { get; set; }

    /// <summary>
    /// 解析归一化裁剪矩形 "x,y,w,h"（各分量 0~1，逗号分隔）：格式合法且宽高 &gt; 0 时
    /// 返回 true，并把分量钳制进 [0,1]（越界钳制，防止越界——裁剪框输出与手改
    /// settings.json 都走这里）。w 或 h ≤ 0（全空/退化矩形）视为非法。
    /// </summary>
    public static bool TryParseCrop(string? spec, out double x, out double y, out double w, out double h)
    {
        x = y = w = h = 0;
        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }
        var parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return false;
        }
        if (!double.TryParse(parts[0], out x) || !double.TryParse(parts[1], out y)
            || !double.TryParse(parts[2], out w) || !double.TryParse(parts[3], out h))
        {
            return false;
        }
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(w) || double.IsNaN(h))
        {
            return false;
        }
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        w = Math.Clamp(w, 0, 1);
        h = Math.Clamp(h, 0, 1);
        return w > 0 && h > 0;
    }

    /// <summary>
    /// 解析实际生效的数据库文件路径（todo 15 设置中心）：DbPath 为 null/空白 →
    /// 默认 %APPDATA%\WorkLog\worklog.db；自定义路径先确保其目录存在（不存在则创建，
    /// 创建失败回退默认——路径解析绝不能让应用崩溃）。路径是含文件名的文件路径，
    /// 只对目录部分建目录。
    /// </summary>
    public string ResolveDbPath()
    {
        if (string.IsNullOrWhiteSpace(DbPath))
        {
            return EntryStore.DefaultDbPath();
        }
        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception)
            {
                // 目录不可创建（非法/无权限路径等）→ 回退默认，保证应用可用。
                return EntryStore.DefaultDbPath();
            }
        }
        return DbPath;
    }
}

/// <summary>
/// JSON settings read/write. Missing or corrupt files fall back to defaults and are
/// rebuilt; Save is atomic (write .tmp then File.Move overwrite).
/// </summary>
public sealed class SettingsService
{
    public static string DefaultPath { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WorkLog",
            "settings.json");

    private const string DefaultHotkey = "Ctrl+Alt+L";
    private const string DefaultTheme = "dark";
    private const string DefaultWidgetTitle = "📋 工作日志";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // settings.json is human-editable (tray balloon tells users to edit the hotkey
        // there): keep "+" and CJK characters literal instead of \uXXXX escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _filePath;

    public SettingsService() : this(DefaultPath)
    {
    }

    /// <summary>cover 平移偏移钳制（todo 24）：NaN 回退 0，越界钳制进 [-1,1]。</summary>
    private static double ClampOffset(double v) => double.IsNaN(v) ? 0 : Math.Clamp(v, -1, 1);

    /// <summary>历史 mojibake 标题检测（todo 32）：早期版本经 GBK 管道写 settings.json，
    /// widgetTitle 可能变成含 U+FFFD 替换字符的串（本机实测："📋 " 后跟一串替换符）或
    /// "📋 宸ヤ綔鏃ュ織"（"工作日志" 的 UTF-8→GBK 误码序列）；此类值一律回退默认标题，
    /// 正常的自定义标题（无 U+FFFD、无该误码序列）不受影响。</summary>
    private static bool IsGarbledTitle(string title)
    {
        if (title.Contains('\uFFFD'))
        {
            return true;
        }
        return title.Contains("宸ヤ綔鏃ュ織", StringComparison.Ordinal);
    }

    public SettingsService(string filePath)
    {
        _filePath = filePath;
    }

    /// <summary>
    /// Loads settings. Missing file or corrupt JSON → defaults, and the file is rebuilt
    /// with the defaults. Missing individual fields fall back to their default values.
    /// Never throws for missing/corrupt file states.
    /// </summary>
    public SettingsData Load()
    {
        if (File.Exists(_filePath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<SettingsData>(
                    File.ReadAllText(_filePath), JsonOptions);
                if (parsed is not null)
                {
                    if (string.IsNullOrWhiteSpace(parsed.Hotkey))
                    {
                        parsed.Hotkey = DefaultHotkey;
                    }
                    if (parsed.Theme != "dark" && parsed.Theme != "light")
                    {
                        parsed.Theme = DefaultTheme;
                    }
                    if (string.IsNullOrWhiteSpace(parsed.WidgetTitle) || IsGarbledTitle(parsed.WidgetTitle))
                    {
                        parsed.WidgetTitle = DefaultWidgetTitle;
                    }
                    // todo 17 主题扩展校验：透明度钳制 [0.50,0.95]（NaN 回退默认）；
                    // 填充方式非法回退 "fill"；裁剪矩形解析失败/退化回退全图。
                    if (double.IsNaN(parsed.CardOpacity))
                    {
                        parsed.CardOpacity = 0.75;
                    }
                    else
                    {
                        parsed.CardOpacity = Math.Clamp(parsed.CardOpacity, 0.50, 0.95);
                    }
                    if (parsed.BackgroundFit != "fill" && parsed.BackgroundFit != "fit"
                        && parsed.BackgroundFit != "center" && parsed.BackgroundFit != "tile"
                        && parsed.BackgroundFit != "cover")
                    {
                        parsed.BackgroundFit = "fill";
                    }
                    if (!SettingsData.TryParseCrop(parsed.BackgroundCrop, out _, out _, out _, out _))
                    {
                        parsed.BackgroundCrop = "0,0,1,1";
                    }
                    // todo 24 cover 平移/缩放钳制：offset 归一化 [-1,1]（NaN 回退 0，
                    // 越界钳制）；zoom ≥1（NaN 或 <1 回退 1）——手改 settings.json 防越界。
                    parsed.BackgroundOffsetX = ClampOffset(parsed.BackgroundOffsetX);
                    parsed.BackgroundOffsetY = ClampOffset(parsed.BackgroundOffsetY);
                    if (double.IsNaN(parsed.BackgroundZoom) || parsed.BackgroundZoom < 1.0)
                    {
                        parsed.BackgroundZoom = 1.0;
                    }
                    return parsed;
                }
            }
            catch (JsonException)
            {
                // Corrupt JSON → fall through to defaults + rebuild.
            }
        }

        var defaults = new SettingsData();
        Save(defaults);
        return defaults;
    }

    /// <summary>
    /// Atomically persists settings: writes <file>.tmp first, then File.Move overwrite.
    /// Ensures the containing directory exists.
    /// </summary>
    public void Save(SettingsData settings)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tmpPath = _filePath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
