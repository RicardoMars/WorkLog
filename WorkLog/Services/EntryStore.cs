using Microsoft.Data.Sqlite;
using System.Globalization;
using System.IO;
using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>SQLite 条目存储。库路径 %APPDATA%\WorkLog\worklog.db；
/// ts 存本地 yyyy-MM-dd HH:mm:ss（秒精度，TEXT 字典序即可正确比较）；
/// 每次操作新建短生命周期连接（SQLite 单文件并发写安全）。
/// 容错语义（todo 35 可靠性C）：所有公开方法对 DB 损坏/IO 类异常（SqliteException/
/// IOException）一律返回空/默认值而不抛——启动时 DbIntegrity.CheckAndRepair 已先
/// 重建坏库，此层是兜底防线（校验后损坏/磁盘满/文件被占用等极端时序），保证 UI
/// 永不因数据库异常崩溃；其他异常（ArgumentNull 等调用错误）照常抛出。</summary>
public class EntryStore
{
    private readonly string _dbPath;

    /// <param name="dbPath">库路径；为 null 时用默认 %APPDATA%\WorkLog\worklog.db（测试传临时路径）。</param>
    public EntryStore(string? dbPath = null)
    {
        _dbPath = dbPath ?? DefaultDbPath();
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        try
        {
            // 正常路径：App.OnStartup 已先跑 DbIntegrity.CheckAndRepair，库必然完好；
            // 此处兜底（库在检查后瞬间损坏/读不了）——建表失败也不让构造抛异常，
            // 后续每次操作按容错语义返回默认值，绝不崩溃。
            InitializeSchema();
        }
        catch (SqliteException)
        {
            // 数据库损坏/不可打开：静默，操作层继续兜底。
        }
        catch (IOException)
        {
            // 磁盘/IO 故障：静默，操作层继续兜底。
        }
    }

    public static string DefaultDbPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkLog", "worklog.db");

    /// <summary>纯函数：今日范围 [今天 00:00:00, 23:59:59.999]。</summary>
    public static DateTimeRange TodayRange()
    {
        var today = DateTime.Today;
        return new DateTimeRange(today, today.AddDays(1).AddMilliseconds(-1));
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS entries (" +
            "id INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "ts TEXT NOT NULL, " +
            "content TEXT NOT NULL);" +
            "CREATE INDEX IF NOT EXISTS idx_entries_ts ON entries(ts);";
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        // Pooling=False：每次操作物理新建/关闭连接（短生命周期语义；否则池会保留文件句柄，
        // 导致测试无法删除临时库文件——SQLite 连接池的经典坑）
        var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        return conn;
    }

    /// <summary>追加一条，时间戳取本地当前时间。返回新条目 id；数据库损坏/IO 故障返回 -1（不抛）。</summary>
    public long AddEntry(string content) => AddEntry(content, DateTime.Now);

    /// <summary>追加一条并指定时间戳（测试/预置历史数据专用，非产品调用路径）。
    /// 数据库损坏/IO 故障返回 -1（不抛），调用方按"保存失败"处理。</summary>
    public long AddEntry(string content, DateTime timestamp)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO entries (ts, content) VALUES ($ts, $content); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$ts", FormatTs(timestamp));
            cmd.Parameters.AddWithValue("$content", content);
            return (long)cmd.ExecuteScalar()!;
        }
        catch (SqliteException)
        {
            return -1;   // 损坏/被占用：返回默认，绝不抛给 UI
        }
        catch (IOException)
        {
            return -1;
        }
    }

    /// <summary>今日全部条目，按 ts 升序。数据库损坏/IO 故障返回空列表（不抛）。</summary>
    public List<Entry> GetToday()
    {
        try
        {
            var range = TodayRange();
            return GetEntries(range.Start, range.End);
        }
        catch (SqliteException)
        {
            return new List<Entry>();   // 损坏：返回空，绝不抛给 UI
        }
        catch (IOException)
        {
            return new List<Entry>();
        }
    }

    /// <summary>删除条目；存在并删除返回 true，不存在返回 false。
    /// 数据库损坏/IO 故障返回 false（不抛）。</summary>
    public bool DeleteEntry(long id)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM entries WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (SqliteException)
        {
            return false;   // 损坏：返回默认，绝不抛给 UI
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>更新条目内容（时间戳与 id 不变；内容由调用方 trim 后传入，本层不修改）。
    /// 存在并更新返回 true，id 不存在返回 false。数据库损坏/IO 故障返回 false（不抛）。</summary>
    public bool UpdateEntry(long id, string content)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE entries SET content = $content WHERE id = $id;";
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (SqliteException)
        {
            return false;   // 损坏/被占用：返回默认，绝不抛给 UI
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>[start, end] 闭区间条目数（两端均含）。数据库损坏/IO 故障返回 0（不抛）。</summary>
    public int CountRange(DateTime start, DateTime end)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM entries WHERE ts >= $start AND ts <= $end;";
            cmd.Parameters.AddWithValue("$start", FormatTs(start));
            cmd.Parameters.AddWithValue("$end", FormatTs(end));
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (SqliteException)
        {
            return 0;   // 损坏：返回默认，绝不抛给 UI
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>[start, end] 闭区间条目，按 ts 升序（同 ts 按 id 升序）。
    /// 数据库损坏/IO 故障返回空列表（不抛）。</summary>
    public List<Entry> GetEntries(DateTime start, DateTime end)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts, content FROM entries " +
                "WHERE ts >= $start AND ts <= $end ORDER BY ts ASC, id ASC;";
            cmd.Parameters.AddWithValue("$start", FormatTs(start));
            cmd.Parameters.AddWithValue("$end", FormatTs(end));
            using var reader = cmd.ExecuteReader();
            var list = new List<Entry>();
            while (reader.Read())
            {
                list.Add(new Entry
                {
                    Id = reader.GetInt64(0),
                    Timestamp = ParseTs(reader.GetString(1)),
                    Content = reader.GetString(2),
                });
            }
            return list;
        }
        catch (SqliteException)
        {
            return new List<Entry>();   // 损坏：返回空，绝不抛给 UI
        }
        catch (IOException)
        {
            return new List<Entry>();
        }
    }

    /// <summary>跨全部日期按内容关键字搜索（不区分 ASCII 大小写），按 ts/id 升序。
    /// 关键字中的 % _ \ 一律按字面量转义（用户输入 "%" 不会变成通配符）；
    /// 空白关键字返回空列表；数据库损坏/IO 故障返回空列表（不抛）。</summary>
    public List<Entry> SearchEntries(string keyword)
    {
        var kw = keyword?.Trim() ?? string.Empty;
        if (kw.Length == 0)
        {
            return new List<Entry>();
        }
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts, content FROM entries " +
                "WHERE content LIKE $pattern ESCAPE '\\' ORDER BY ts ASC, id ASC;";
            cmd.Parameters.AddWithValue("$pattern", "%" + EscapeLike(kw) + "%");
            using var reader = cmd.ExecuteReader();
            var list = new List<Entry>();
            while (reader.Read())
            {
                list.Add(new Entry
                {
                    Id = reader.GetInt64(0),
                    Timestamp = ParseTs(reader.GetString(1)),
                    Content = reader.GetString(2),
                });
            }
            return list;
        }
        catch (SqliteException)
        {
            return new List<Entry>();   // 损坏：返回空，绝不抛给 UI
        }
        catch (IOException)
        {
            return new List<Entry>();
        }
    }

    /// <summary>LIKE 通配符转义（配合 ESCAPE '\'）：反斜杠必须先转，避免二次转义。</summary>
    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string FormatTs(DateTime dt) =>
        dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime ParseTs(string s) =>
        DateTime.ParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
