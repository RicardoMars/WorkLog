using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// SettingsService JSON read/write tests. All tests use a per-test temp directory
/// (Path.GetTempPath() + Guid) and clean up afterwards — never the real %APPDATA%.
/// </summary>
public class SettingsServiceTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "worklog-settings-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Load_FileMissing_ReturnsDefaultsAndRebuildsFile()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal("Ctrl+Alt+L", settings.Hotkey);
            Assert.True(settings.AutoStart);
            Assert.Null(settings.WindowX);
            Assert.Null(settings.WindowY);
            Assert.False(settings.WindowLocked);   // todo 12: 默认解锁
            Assert.True(File.Exists(path), "Load must rebuild the settings file when missing");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptJson_ReturnsDefaultsWithoutThrowingAndRebuildsFile()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"hotkey\": \"broken"); // invalid JSON
            var service = new SettingsService(path);

            SettingsData settings;
            var ex = Record.Exception(() => settings = service.Load());

            Assert.Null(ex);
            settings = service.Load(); // second call proves stability after rebuild
            Assert.Equal("Ctrl+Alt+L", settings.Hotkey);
            Assert.True(settings.AutoStart);
            Assert.Null(settings.WindowX);
            Assert.Null(settings.WindowY);
            Assert.True(File.Exists(path), "corrupt file must be rebuilt with defaults");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptJson_FileContainsValidJsonAfterRebuild()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "not-json-at-all{{{{");
            var service = new SettingsService(path);

            service.Load();

            var raw = File.ReadAllText(path);
            Assert.Contains("\"hotkey\": \"Ctrl+Alt+L\"", raw);
            Assert.Contains("\"autoStart\": true", raw);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsAllFields()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var service = new SettingsService(path);

            service.Save(new SettingsData
            {
                Hotkey = "Ctrl+Alt+Shift+M",
                WindowX = 120,
                WindowY = -40,
                AutoStart = false,
                WindowLocked = true,
            });

            var loaded = service.Load();
            Assert.Equal("Ctrl+Alt+Shift+M", loaded.Hotkey);
            Assert.Equal(120, loaded.WindowX);
            Assert.Equal(-40, loaded.WindowY);
            Assert.False(loaded.AutoStart);
            Assert.True(loaded.WindowLocked);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_ZeroAndNullAreDistinct_RoundTrips()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var service = new SettingsService(path);

            service.Save(new SettingsData { WindowX = 0, WindowY = null });

            var loaded = service.Load();
            Assert.Equal(0, loaded.WindowX);
            Assert.Null(loaded.WindowY);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Save_NoTmpFileLeftBehind()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var service = new SettingsService(path);

            service.Save(new SettingsData());

            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"), "atomic save must not leave the .tmp file behind");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_PartialJson_MissingFieldsFallBackToDefaults()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"windowX\": 42 }");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal(42, settings.WindowX);
            Assert.Equal("Ctrl+Alt+L", settings.Hotkey); // missing -> default
            Assert.True(settings.AutoStart);             // missing -> default
            Assert.False(settings.WindowLocked);         // missing -> default（todo 12）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
