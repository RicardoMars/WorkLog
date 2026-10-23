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
    {        var dir = NewTempDir();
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

    // ---------------- 备份列表 / 恢复 ----------------

    /// <summary>建一个真实可用的 SQLite 库（quick_check 通过），用于恢复链路测试。</summary>
    private static string WriteRealDb(string dir, params string[] contents)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "worklog.db");
        var store = new EntryStore(path);
        foreach (var content in contents)
        {
            store.AddEntry(content, new DateTime(2026, 8, 1, 9, 0, 0));
        }
        return path;
    }

    private static string[] Contents(string dbPath) =>
        new EntryStore(dbPath)
            .GetEntries(new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999))
            .Select(e => e.Content)
            .ToArray();

    [Fact]
    public void ListBackups_ReturnsOnlyRotationCopies_NewestFirst()
    {
        var dir = NewTempDir();
        var backups = Path.Combine(dir, "backups");
        Directory.CreateDirectory(backups);
        try
        {
            var newest = Path.Combine(backups, "worklog.db.bak");
            var older = Path.Combine(backups, "worklog.db.bak.1");
            File.WriteAllText(newest, "new");
            File.WriteAllText(older, "old");
            File.SetLastWriteTime(newest, new DateTime(2026, 10, 23, 12, 0, 0));
            File.SetLastWriteTime(older, new DateTime(2026, 10, 22, 12, 0, 0));
            // 恢复前快照 / 无关文件不得出现在"轮转备份"列表中。
            File.WriteAllText(Path.Combine(backups, "worklog.db.pre-restore-20261023120000"), "safety");
            File.WriteAllText(Path.Combine(backups, "unrelated.txt"), "x");

            var items = BackupService.ListBackups(backups);

            Assert.Equal(new[] { "worklog.db.bak", "worklog.db.bak.1" },
                items.Select(i => i.Name).ToArray());
            Assert.Contains("KB", items[0].DisplayName);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ListBackups_MissingDir_ReturnsEmpty()
    {
        var dir = NewTempDir();
        try
        {
            Assert.Empty(BackupService.ListBackups(Path.Combine(dir, "nope")));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Restore_ValidBackup_ReplacesDbAndKeepsPreRestoreSnapshot()
    {
        var dir = NewTempDir();
        var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
        var backupDir = Path.Combine(dir, "backups");
        Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", backupDir);
        try
        {
            var live = WriteRealDb(Path.Combine(dir, "live"), "当前条目");
            var backup = WriteRealDb(Path.Combine(dir, "snapshot"), "备份条目");

            var ok = BackupService.Restore(backup, live, out var safety);

            Assert.True(ok);
            Assert.NotNull(safety);
            Assert.True(File.Exists(safety!), "恢复前必须保留当前库快照");
            Assert.Equal(new[] { "备份条目" }, Contents(live));
            Assert.Equal(new[] { "当前条目" }, Contents(safety!));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Restore_MissingDbTarget_CreatesItWithoutSafetyCopy()
    {
        var dir = NewTempDir();
        var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
        Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", Path.Combine(dir, "backups"));
        try
        {
            var backup = WriteRealDb(Path.Combine(dir, "snapshot"), "备份条目");
            var live = Path.Combine(dir, "fresh", "worklog.db");

            Assert.True(BackupService.Restore(backup, live, out var safety));

            Assert.Null(safety);   // 原本没有库：无需快照
            Assert.Equal(new[] { "备份条目" }, Contents(live));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Restore_InvalidBackup_ReturnsFalse_DoesNotTouchLiveDb()
    {
        var dir = NewTempDir();
        var old = Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR");
        var backupDir = Path.Combine(dir, "backups");
        Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", backupDir);
        try
        {
            var live = WriteRealDb(Path.Combine(dir, "live"), "当前条目");
            var badBackup = Path.Combine(dir, "bad.db.bak");
            File.WriteAllText(badBackup, "not a sqlite database");

            Assert.False(BackupService.Restore(badBackup, live, out var safety));

            Assert.Null(safety);                                  // 校验失败发生在快照之前
            Assert.Equal(new[] { "当前条目" }, Contents(live));    // 当前库未被改动
            Assert.False(Directory.Exists(backupDir)
                && Directory.GetFiles(backupDir, "worklog.db.pre-restore-*").Length > 0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKLOG_BACKUP_DIR", old);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Restore_MissingBackup_ReturnsFalse_DoesNotThrow()
    {
        var dir = NewTempDir();
        try
        {
            var live = WriteRealDb(Path.Combine(dir, "live"), "当前条目");

            var ex = Record.Exception(() =>
                Assert.False(BackupService.Restore(Path.Combine(dir, "nope.bak"), live, out _)));

            Assert.Null(ex);
            Assert.Equal(new[] { "当前条目" }, Contents(live));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
