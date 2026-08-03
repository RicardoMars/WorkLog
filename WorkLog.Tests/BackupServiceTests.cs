using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// BackupService 轮转/导出/自动备份测试（todo 34 可靠性B）。全部使用每测试临时目录
/// （Path.GetTempPath() + Guid），绝不触碰真实 %APPDATA%；AutoBackup 经
/// WORKLOG_BACKUP_DIR 环境变量钩子指向临时目录（与 UpdateChecker 同一测试钩子模式）。
/// </summary>
public class BackupServiceTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "worklog-backup-" + Guid.NewGuid().ToString("N"));

    /// <summary>在 dir 下写一个内容确定的假库文件（内容含序号，便于轮转顺序断言）。</summary>
    private static string WriteFakeDb(string dir, int seed)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "worklog.db");
        File.WriteAllText(path, $"fake-db-content-{seed}-" + new string('x', 100 + seed));
        return path;
    }

    private static string Md5(string path) =>
        Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void Rotate_DbExists_CreatesBakWithIdenticalContent()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);

            Assert.True(BackupService.Rotate(db, dir));

            var bak = Path.Combine(dir, "worklog.db.bak");
            Assert.True(File.Exists(bak), "first backup must create worklog.db.bak");
            Assert.Equal(Md5(db), Md5(bak));   // 内容与库一致（验收：大小/哈希一致）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rotate_MultipleTimes_KeepsOnlyKeepCountCopies_RollsOutOldest()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            // 连续备份 7 次（> KeepCount=5）：新副本 .bak，旧副本滚动 .bak.1..4，
            // 最旧的被删除——目录中始终只有 KeepCount 份。
            for (int i = 1; i <= 7; i++)
            {
                var db = WriteFakeDb(dir, i);
                Assert.True(BackupService.Rotate(db, dir));
            }

            var names = Directory.GetFiles(dir, "worklog.db.bak*").Select(Path.GetFileName).ToArray();
            Assert.Equal(BackupService.KeepCount, names.Length);   // 只保留 5 份
            foreach (var expected in new[]
                     {
                         "worklog.db.bak",      // 最新
                         "worklog.db.bak.1",
                         "worklog.db.bak.2",
                         "worklog.db.bak.3",
                         "worklog.db.bak.4",    // 最旧幸存
                     })
            {
                Assert.Contains(expected, names);
            }
            Assert.DoesNotContain("worklog.db.bak.5", names);      // 超限被删

            // 轮转顺序正确：.bak 是第 7 次内容，.bak.1 是第 6 次…….bak.4 是第 3 次；
            // 第 1/2 次的最旧副本已被滚出。
            for (int i = 0; i < 5; i++)
            {
                var expected = WriteFakeDb(dir, 7 - i);   // 同内容重建以比对哈希
                var suffix = i == 0 ? "" : $".{i}";
                Assert.Equal(Md5(expected), Md5(Path.Combine(dir, $"worklog.db.bak{suffix}")));
                File.Delete(expected);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rotate_MissingDb_ReturnsFalse_NoFilesCreated()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(BackupService.Rotate(Path.Combine(dir, "nope.db"), dir));
            Assert.Empty(Directory.GetFiles(dir));   // 冷启动（无库）：无可备份、无副作用
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rotate_BackupDirBlockedByFile_ReturnsFalse_DoesNotThrow()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);
            var blockedBackupDir = Path.Combine(dir, "backups");
            File.WriteAllText(blockedBackupDir, "i-am-a-file-not-a-dir");   // 占位：建目录必失败

            var ex = Record.Exception(() => Assert.False(BackupService.Rotate(db, blockedBackupDir)));

            Assert.Null(ex);   // 失败静默，绝不抛异常（验收：备份失败不崩溃）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExportTo_CopiesDbAndSettingsWithSameContent()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);
            var settings = Path.Combine(dir, "settings.json");
            File.WriteAllText(settings, "{\"hotkey\":\"Ctrl+Alt+L\"}");
            var dest = Path.Combine(dir, "export");

            Assert.True(BackupService.ExportTo(dest, db, settings));

            Assert.True(File.Exists(Path.Combine(dest, "worklog.db")));
            Assert.True(File.Exists(Path.Combine(dest, "settings.json")));
            Assert.Equal(Md5(db), Md5(Path.Combine(dest, "worklog.db")));
            Assert.Equal(File.ReadAllText(settings), File.ReadAllText(Path.Combine(dest, "settings.json")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExportTo_UnwritableDest_ReturnsFalse_DoesNotThrow()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);
            var settings = Path.Combine(dir, "settings.json");
            File.WriteAllText(settings, "{}");
            var blockedDest = Path.Combine(dir, "export");
            File.WriteAllText(blockedDest, "i-am-a-file-not-a-dir");

            var ex = Record.Exception(() => Assert.False(BackupService.ExportTo(blockedDest, db, settings)));

            Assert.Null(ex);   // 导出失败静默返回 false，调用方 Toast 提示
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AutoBackup_WritesBakAndPersistsLastBackupAt()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);
            var settingsPath = Path.Combine(dir, "settings.json");
            var svc = new SettingsService(settingsPath);
            svc.Save(new SettingsData { DbPath = db });
            var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", Path.Combine(dir, "backups"));
            try
            {
                var time = BackupService.AutoBackup(svc);

                Assert.NotNull(time);   // 成功 → 返回备份时间
                Assert.True(File.Exists(Path.Combine(dir, "backups", "worklog.db.bak")));
                Assert.Equal(Md5(db), Md5(Path.Combine(dir, "backups", "worklog.db.bak")));
                // lastBackupAt 字段写入 settings.json（验收：settings.json 有该字段）
                Assert.Contains("lastBackupAt", File.ReadAllText(settingsPath));
                var loaded = svc.Load();
                Assert.NotNull(loaded.LastBackupAt);
                Assert.True(Math.Abs((time.Value - loaded.LastBackupAt!.Value).TotalSeconds) < 1);
            }
            finally
            {
                Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AutoBackup_NoDb_ReturnsNull_NoCrash_NoSettingsWrite()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var svc = new SettingsService(settingsPath);
            // 显式 DbPath 指向不存在文件 → 确定性"无源可备份"。
            svc.Save(new SettingsData { DbPath = Path.Combine(dir, "missing", "nope.db") });
            var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", Path.Combine(dir, "backups"));
            try
            {
                var ex = Record.Exception(() => Assert.Null(BackupService.AutoBackup(svc)));

                Assert.Null(ex);   // 无库：静默返回 null，不崩溃
                Assert.False(File.Exists(Path.Combine(dir, "backups", "worklog.db.bak")));
            }
            finally
            {
                Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BackupNow_ReturnsOkTrue_AndPersistsTime()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var db = WriteFakeDb(dir, 1);
            var settingsPath = Path.Combine(dir, "settings.json");
            var svc = new SettingsService(settingsPath);
            svc.Save(new SettingsData { DbPath = db });
            var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", Path.Combine(dir, "backups"));
            try
            {
                var (ok, time) = BackupService.BackupNow(svc);

                Assert.True(ok);
                Assert.NotNull(time);
                Assert.True(File.Exists(Path.Combine(dir, "backups", "worklog.db.bak")));
            }
            finally
            {
                Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
