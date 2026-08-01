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
                    if (string.IsNullOrWhiteSpace(parsed.WidgetTitle))
                    {
                        parsed.WidgetTitle = DefaultWidgetTitle;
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
