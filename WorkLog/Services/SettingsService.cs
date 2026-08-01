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
