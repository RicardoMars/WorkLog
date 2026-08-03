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
            Assert.Null(settings.DbPath);          // todo 15: 默认用 %APPDATA% 库
            Assert.Equal("dark", settings.Theme);  // todo 15: 默认深色
            Assert.True(settings.AutoCollapse);    // todo 15: 默认自动收缩开
            Assert.Equal("📋 工作日志", settings.WidgetTitle); // todo 15: 默认标题
            Assert.Equal(0.75, settings.CardOpacity);          // todo 17: 默认卡片不透明度 75%
            Assert.Null(settings.BackgroundImagePath);         // todo 17: 默认无背景图
            Assert.Equal("fill", settings.BackgroundFit);      // todo 17: 默认填充"拉伸"
            Assert.Equal("0,0,1,1", settings.BackgroundCrop);  // todo 17: 默认裁剪全图
            Assert.Equal(0, settings.BackgroundOffsetX);       // todo 24: 默认 cover 水平居中
            Assert.Equal(0, settings.BackgroundOffsetY);       // todo 24: 默认 cover 垂直居中
            Assert.Equal(1.0, settings.BackgroundZoom);        // todo 24: 默认 cover 缩放 1（基准）
            Assert.Null(settings.LastBackupAt);                // todo 34: 默认从未备份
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
                DbPath = @"C:\tmp\mydb.db",       // todo 15
                Theme = "light",                  // todo 15
                AutoCollapse = false,             // todo 15
                WidgetTitle = "我的工作日志",      // todo 15
                CardOpacity = 0.5,                // todo 17
                BackgroundImagePath = @"C:\tmp\bg.png", // todo 17
                BackgroundFit = "tile",           // todo 17
                BackgroundCrop = "0.25,0.25,0.5,0.5",   // todo 17
                BackgroundOffsetX = 0.75,         // todo 24
                BackgroundOffsetY = -0.5,         // todo 24
                BackgroundZoom = 2.5,             // todo 24
                LastBackupAt = new DateTime(2026, 8, 3, 9, 30, 0),   // todo 34
            });

            var loaded = service.Load();
            Assert.Equal("Ctrl+Alt+Shift+M", loaded.Hotkey);
            Assert.Equal(120, loaded.WindowX);
            Assert.Equal(-40, loaded.WindowY);
            Assert.False(loaded.AutoStart);
            Assert.True(loaded.WindowLocked);
            Assert.Equal(@"C:\tmp\mydb.db", loaded.DbPath);
            Assert.Equal("light", loaded.Theme);
            Assert.False(loaded.AutoCollapse);
            Assert.Equal("我的工作日志", loaded.WidgetTitle);
            Assert.Equal(0.5, loaded.CardOpacity);
            Assert.Equal(@"C:\tmp\bg.png", loaded.BackgroundImagePath);
            Assert.Equal("tile", loaded.BackgroundFit);
            Assert.Equal("0.25,0.25,0.5,0.5", loaded.BackgroundCrop);
            Assert.Equal(0.75, loaded.BackgroundOffsetX);   // todo 24: round-trip
            Assert.Equal(-0.5, loaded.BackgroundOffsetY);   // todo 24: round-trip
            Assert.Equal(2.5, loaded.BackgroundZoom);       // todo 24: round-trip
            Assert.Equal(new DateTime(2026, 8, 3, 9, 30, 0), loaded.LastBackupAt);   // todo 34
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
            Assert.Null(settings.DbPath);                // missing -> default（todo 15）
            Assert.Equal("dark", settings.Theme);        // missing -> default（todo 15）
            Assert.True(settings.AutoCollapse);          // missing -> default（todo 15）
            Assert.Equal("📋 工作日志", settings.WidgetTitle); // missing -> default（todo 15）
            Assert.Equal(0.75, settings.CardOpacity);    // missing -> default（todo 17）
            Assert.Null(settings.BackgroundImagePath);   // missing -> default（todo 17）
            Assert.Equal("fill", settings.BackgroundFit);// missing -> default（todo 17）
            Assert.Equal("0,0,1,1", settings.BackgroundCrop); // missing -> default（todo 17）
            Assert.Equal(0, settings.BackgroundOffsetX); // missing -> default（todo 24）
            Assert.Equal(0, settings.BackgroundOffsetY); // missing -> default（todo 24）
            Assert.Equal(1.0, settings.BackgroundZoom);  // missing -> default（todo 24）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_InvalidTheme_FallsBackToDark()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"theme\": \"pink\" }");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal("dark", settings.Theme);   // 非法主题回退默认（todo 15）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_WhitespaceTitle_FallsBackToDefault()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"widgetTitle\": \"   \" }");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal("📋 工作日志", settings.WidgetTitle);   // 空白标题回退默认（todo 15）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- mojibake 标题回退（todo 32：GBK 管道写入的历史乱码） ----------------

    [Fact]
    public void Load_TitleWithReplacementChars_FallsBackToDefault()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            // 历史 mojibake（本机实测）：📋 后跟一串 U+FFFD 替换字符 + 残留符
            File.WriteAllText(path, "{ \"widgetTitle\": \"\uD83D\uDCCB \uFFFD\uFFFD\uFFFD\uFFFD\uFFFD\uFFFD\" }");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal("📋 工作日志", settings.WidgetTitle);   // 含替换字符 → 回退默认（todo 32）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_TitleWithGbKMisDecodeSequence_FallsBackToDefault()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            // "工作日志" 的 UTF-8→GBK 误码序列（另一台机器的历史形态）
            File.WriteAllText(path, "{ \"widgetTitle\": \"📋 宸ヤ綔鏃ュ織\" }");
            var service = new SettingsService(path);

            var settings = service.Load();

            Assert.Equal("📋 工作日志", settings.WidgetTitle);   // GBK 误码序列 → 回退默认（todo 32）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_CustomTitleWithoutDefaultPrefix_IsPreserved()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            // 正常自定义标题（无 📋 前缀、无 U+FFFD）不得被误判为 mojibake（todo 32）
            File.WriteAllText(path, "{ \"widgetTitle\": \"我的工作日志\" }");

            Assert.Equal("我的工作日志", new SettingsService(path).Load().WidgetTitle);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- ResolveDbPath（todo 15：数据库路径解析） ----------------

    [Fact]
    public void ResolveDbPath_NullOrWhitespace_ReturnsDefaultDbPath()
    {
        Assert.Equal(EntryStore.DefaultDbPath(), new SettingsData().ResolveDbPath());
        Assert.Equal(EntryStore.DefaultDbPath(), new SettingsData { DbPath = "" }.ResolveDbPath());
        Assert.Equal(EntryStore.DefaultDbPath(), new SettingsData { DbPath = "   " }.ResolveDbPath());
    }

    [Fact]
    public void ResolveDbPath_CustomPath_CreatesDirectoryAndReturnsPath()
    {
        var dir = NewTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "sub", "mydb.db");
            var settings = new SettingsData { DbPath = dbPath };

            var resolved = settings.ResolveDbPath();

            Assert.Equal(dbPath, resolved);
            Assert.True(Directory.Exists(Path.GetDirectoryName(dbPath)), "custom db directory must be created");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResolveDbPath_FileWithoutDirectory_ReturnsAsIs()
    {
        // 无目录部分的相对文件名：不做建目录（GetDirectoryName 为空），原样返回。
        Assert.Equal("mydb.db", new SettingsData { DbPath = "mydb.db" }.ResolveDbPath());
    }

    // ---------------- 主题扩展校验（todo 17：透明度 / 背景图 / 填充 / 裁剪） ----------------

    [Fact]
    public void Load_CardOpacityOutOfRange_ClampedTo50And95()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var lowPath = Path.Combine(dir, "low.json");
            var highPath = Path.Combine(dir, "high.json");
            File.WriteAllText(lowPath, "{ \"cardOpacity\": 0.1 }");
            File.WriteAllText(highPath, "{ \"cardOpacity\": 2.0 }");

            Assert.Equal(0.5, new SettingsService(lowPath).Load().CardOpacity);   // 钳到下限 50%
            Assert.Equal(0.95, new SettingsService(highPath).Load().CardOpacity); // 钳到上限 95%
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_InvalidFit_FallsBackToFill()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"backgroundFit\": \"zoom\" }");

            Assert.Equal("fill", new SettingsService(path).Load().BackgroundFit);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_InvalidOrDegenerateCrop_FallsBackToFullImage()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            // 格式错误（3 段）与退化矩形（w=0）都回退全图。
            var badFormat = Path.Combine(dir, "bad.json");
            var degenerate = Path.Combine(dir, "deg.json");
            File.WriteAllText(badFormat, "{ \"backgroundCrop\": \"1,2,3\" }");
            File.WriteAllText(degenerate, "{ \"backgroundCrop\": \"0.5,0.5,0,0.5\" }");

            Assert.Equal("0,0,1,1", new SettingsService(badFormat).Load().BackgroundCrop);
            Assert.Equal("0,0,1,1", new SettingsService(degenerate).Load().BackgroundCrop);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryParseCrop_ValidSpec_ParsesAndClampsOutOfRangeComponents()
    {
        Assert.True(SettingsData.TryParseCrop("0.25,0.25,0.5,0.5", out double x, out double y, out double w, out double h));
        Assert.Equal(0.25, x);
        Assert.Equal(0.25, y);
        Assert.Equal(0.5, w);
        Assert.Equal(0.5, h);

        // 越界分量被钳制进 [0,1]（裁剪框输出与手改 settings.json 都保证不越界）。
        Assert.True(SettingsData.TryParseCrop("1.5,0.5,0.5,0.5", out x, out _, out _, out _));
        Assert.Equal(1.0, x);
        Assert.True(SettingsData.TryParseCrop("-1,0.5,0.5,0.5", out x, out _, out _, out _));
        Assert.Equal(0.0, x);
    }

    [Fact]
    public void TryParseCrop_InvalidSpec_ReturnsFalse()
    {
        // 空/空白、段数不对、非数字、NaN、退化宽高 → 全部非法。
        Assert.False(SettingsData.TryParseCrop(null, out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("", out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("1,2,3", out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("a,b,c,d", out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("0,0,1,NaN", out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("0,0,0,0.5", out _, out _, out _, out _));
        Assert.False(SettingsData.TryParseCrop("0.5,0.5,0.5,0", out _, out _, out _, out _));
    }

    // ---------------- cover 模式校验（todo 24：平移偏移 / 缩放倍率钳制） ----------------

    [Fact]
    public void Load_CoverFit_IsAccepted()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"backgroundFit\": \"cover\" }");

            Assert.Equal("cover", new SettingsService(path).Load().BackgroundFit);   // 新合法值
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_OffsetOutOfRange_ClampedToMinusOneAndOne()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var highPath = Path.Combine(dir, "high.json");
            var lowPath = Path.Combine(dir, "low.json");
            var nanPath = Path.Combine(dir, "nan.json");
            File.WriteAllText(highPath, "{ \"backgroundOffsetX\": 5.0, \"backgroundOffsetY\": 3.0 }");
            File.WriteAllText(lowPath, "{ \"backgroundOffsetX\": -5.0, \"backgroundOffsetY\": -3.0 }");
            File.WriteAllText(nanPath, "{ \"backgroundOffsetX\": NaN, \"backgroundOffsetY\": NaN }");

            Assert.Equal(1.0, new SettingsService(highPath).Load().BackgroundOffsetX);
            Assert.Equal(1.0, new SettingsService(highPath).Load().BackgroundOffsetY);
            Assert.Equal(-1.0, new SettingsService(lowPath).Load().BackgroundOffsetX);
            Assert.Equal(-1.0, new SettingsService(lowPath).Load().BackgroundOffsetY);
            Assert.Equal(0.0, new SettingsService(nanPath).Load().BackgroundOffsetX);   // NaN 回退 0
            Assert.Equal(0.0, new SettingsService(nanPath).Load().BackgroundOffsetY);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_ZoomBelowOneOrNaN_FallsBackToOne()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var lowPath = Path.Combine(dir, "low.json");
            var nanPath = Path.Combine(dir, "nan.json");
            var validPath = Path.Combine(dir, "valid.json");
            File.WriteAllText(lowPath, "{ \"backgroundZoom\": 0.4 }");
            File.WriteAllText(nanPath, "{ \"backgroundZoom\": NaN }");
            File.WriteAllText(validPath, "{ \"backgroundZoom\": 3.2 }");

            Assert.Equal(1.0, new SettingsService(lowPath).Load().BackgroundZoom);      // <1 回退 1
            Assert.Equal(1.0, new SettingsService(nanPath).Load().BackgroundZoom);      // NaN 回退 1
            Assert.Equal(3.2, new SettingsService(validPath).Load().BackgroundZoom);    // ≥1 原样保留
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
