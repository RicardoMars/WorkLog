using System.IO;
using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// DbIntegrity 崩溃容错测试（todo 35 可靠性C）+ EntryStore 容错语义。
/// 全部使用每测试临时目录（Path.GetTempPath() + Guid），损坏构造只发生在临时库上，
/// 测试后整目录删除——绝不触碰真实 %APPDATA%\WorkLog 用户库（项目"测试数据自清理"约定）。
/// </summary>
public class DbIntegrityTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "worklog-integrity-" + Guid.NewGuid().ToString("N"));

    private static string Md5(string path) =>
        Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(path)));

    /// <summary>在 dir 下建一个含 1 条记录的正常库，返回库路径。</summary>
    private static string WriteHealthyDb(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "worklog.db");
        var store = new EntryStore(path);
        store.AddEntry("正常条目", new DateTime(2026, 8, 3, 9, 30, 0));
        return path;
    }

    /// <summary>把 dbPath 内容覆写为确定性的垃圾字节（构造损坏：先写正常库再破坏——模拟
    /// 运行中崩溃/磁盘故障导致的文件损坏，SQLite 打开即报"file is not a database"）。</summary>
    private static void CorruptDb(string dbPath)
    {
        var garbage = new byte[4096];
        for (int i = 0; i < garbage.Length; i++)
        {
            garbage[i] = (byte)(0xA0 + (i % 32));   // 非零确定性字节，绝不可能是合法 SQLite 页
        }
        File.WriteAllBytes(dbPath, garbage);
    }

    // ---------------- 校验：无库 / 正常库 ----------------

    [Fact]
    public void CheckAndRepair_MissingDb_ReturnsNotRepaired_NoSideEffects()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "nope.db");

            var (repaired, backupPath) = DbIntegrity.CheckAndRepair(path);

            Assert.False(repaired);                 // 冷启动：无需处理
            Assert.Null(backupPath);
            Assert.Empty(Directory.GetFiles(dir));  // 零副作用：不产生任何文件
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CheckAndRepair_HealthyDb_ReturnsNotRepaired_DataIntact()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = WriteHealthyDb(dir);
            var before = Md5(path);

            var (repaired, backupPath) = DbIntegrity.CheckAndRepair(path);

            Assert.False(repaired);                 // quick_check == "ok"：不触发
            Assert.Null(backupPath);
            Assert.Equal(before, Md5(path));        // 库文件分毫未动
            var entries = new EntryStore(path).GetEntries(
                new DateTime(2026, 8, 3), new DateTime(2026, 8, 3, 23, 59, 59));
            var entry = Assert.Single(entries);     // 数据完整
            Assert.Equal("正常条目", entry.Content);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- 校验：损坏检测 + 备份 + 重建 ----------------

    [Fact]
    public void CheckAndRepair_CorruptDb_BacksUpCorruptFileAndRebuildsUsableDb()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = WriteHealthyDb(dir);
            CorruptDb(path);
            var garbageMd5 = Md5(path);

            var (repaired, backupPath) = DbIntegrity.CheckAndRepair(path);

            Assert.True(repaired);                                  // 检测到损坏
            Assert.NotNull(backupPath);                             // 坏档已改名备份
            Assert.Matches(@"worklog\.db\.corrupt-\d{14}", Path.GetFileName(backupPath!));
            Assert.True(File.Exists(backupPath!), ".corrupt-* 备份必须存在");
            Assert.Equal(garbageMd5, Md5(backupPath!));             // 备份内容 = 原坏档字节（绝不覆盖）
            Assert.NotEqual(path, backupPath);                      // 原路径与备份不同一文件

            // 重建后的新库可建表可读写（验收：损坏恢复后记录/读取正常）。
            // 用显式日期区间查询：GetToday() 依赖运行当天，跨日期后该用例必挂。
            var store = new EntryStore(path);
            var newId = store.AddEntry("重建后记录", new DateTime(2026, 8, 3, 10, 0, 0));
            Assert.True(newId > 0);
            var entries = store.GetEntries(
                new DateTime(2026, 8, 3), new DateTime(2026, 8, 3, 23, 59, 59, 999));
            var entry = Assert.Single(entries);
            Assert.Equal("重建后记录", entry.Content);
            Assert.Equal(newId, entry.Id);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CheckAndRepair_ZeroLengthDb_NoRepairNeeded_SchemaCreatedOnUse()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "worklog.db");
            File.WriteAllBytes(path, Array.Empty<byte>());   // 0 字节文件

            var (repaired, backupPath) = DbIntegrity.CheckAndRepair(path);

            // SQLite 语义：0 字节文件是合法空库，quick_check 返回 "ok"——无需修复
            //（且无可丢失数据）；EntryStore 首次打开自动建表，功能完全正常。
            Assert.False(repaired);
            Assert.Null(backupPath);
            Assert.True(new EntryStore(path).AddEntry("空库自动建表") > 0);   // 首用即建表可写
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- 容错：修复流程自身失败必须静默 ----------------

    [Fact]
    public void CheckAndRepair_BackupFailure_ReturnsNotRepaired_DoesNotThrow()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            // dbPath 指向一个目录：File.Exists 为 true → quick_check 打开失败视同损坏 →
            // BackupCorrupt 的 File.Copy 对目录抛 IOException → 整体静默返回。
            var dirPath = Path.Combine(dir, "fake-db");
            Directory.CreateDirectory(dirPath);

            var ex = Record.Exception(() =>
            {
                var (repaired, backupPath) = DbIntegrity.CheckAndRepair(dirPath);
                Assert.False(repaired);
                Assert.Null(backupPath);
            });

            Assert.Null(ex);   // 修复失败绝不上抛（校验不能拖垮启动）
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- EntryStore 容错：损坏库上返回默认值不抛 ----------------

    [Fact]
    public void EntryStore_OnCorruptDb_ReturnsDefaults_DoesNotThrow()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "worklog.db");
            CorruptDb(path);   // 纯垃圾字节：连建表都做不了

            EntryStore store = null!;   // 构造在闭包内完成（Record.Exception 捕获异常）
            var ctorEx = Record.Exception(() => store = new EntryStore(path));
            Assert.Null(ctorEx);   // 构造（建表）也必须容错，不抛

            var addEx = Record.Exception(() => Assert.Equal(-1, store.AddEntry("会失败")));
            Assert.Null(addEx);    // 损坏 → -1 而非抛

            var updateEx = Record.Exception(() => Assert.False(store.UpdateEntry(1, "会失败")));
            Assert.Null(updateEx); // 损坏 → false 而非抛

            var getEx = Record.Exception(() => Assert.Empty(store.GetToday()));
            Assert.Null(getEx);    // 损坏 → 空列表而非抛

            var countEx = Record.Exception(() => Assert.Equal(0, store.CountRange(DateTime.Now, DateTime.Now)));
            Assert.Null(countEx);  // 损坏 → 0 而非抛

            var delEx = Record.Exception(() => Assert.False(store.DeleteEntry(1)));
            Assert.Null(delEx);    // 损坏 → false 而非抛

            var rangeEx = Record.Exception(() => Assert.Empty(store.GetEntries(DateTime.Now, DateTime.Now)));
            Assert.Null(rangeEx);  // 损坏 → 空列表而非抛
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EntryStore_NonDbExceptions_StillThrow_NotSwallowed()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = WriteHealthyDb(dir);
            var store = new EntryStore(path);

            // 用原生连接把 ts 改成非法格式（秒=60 非法）：读取时 ParseTs 抛 FormatException
            // ——它不在容错集（只容错 SqliteException/IOException）内，必须照常上抛、绝不
            // 静默吞掉（数据格式类损坏由上层发现，与"DB 损坏返回默认"语义区分）。
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE entries SET ts = '2026-08-03 22:00:60';";
                cmd.ExecuteNonQuery();
            }

            Assert.Throws<FormatException>(() => store.GetEntries(
                new DateTime(2026, 8, 3), new DateTime(2026, 8, 3, 23, 59, 59)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
