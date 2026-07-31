using Microsoft.Data.Sqlite;
using System.Globalization;
using System.IO;
using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>SQLite 条目存储。库路径 %APPDATA%\WorkLog\worklog.db；
/// ts 存本地 yyyy-MM-dd HH:mm:ss（秒精度，TEXT 字典序即可正确比较）；
/// 每次操作新建短生命周期连接（SQLite 单文件并发写安全）。</summary>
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
        InitializeSchema();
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

    /// <summary>追加一条，时间戳取本地当前时间。返回新条目 id。</summary>
    public long AddEntry(string content) => AddEntry(content, DateTime.Now);

    /// <summary>追加一条并指定时间戳（测试/预置历史数据专用，非产品调用路径）。</summary>
    public long AddEntry(string content, DateTime timestamp)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO entries (ts, content) VALUES ($ts, $content); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$ts", FormatTs(timestamp));
        cmd.Parameters.AddWithValue("$content", content);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>今日全部条目，按 ts 升序。</summary>
    public List<Entry> GetToday()
    {
        var range = TodayRange();
        return GetEntries(range.Start, range.End);
    }

    /// <summary>删除条目；存在并删除返回 true，不存在返回 false。</summary>
    public bool DeleteEntry(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM entries WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>[start, end] 闭区间条目数（两端均含）。</summary>
    public int CountRange(DateTime start, DateTime end)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM entries WHERE ts >= $start AND ts <= $end;";
        cmd.Parameters.AddWithValue("$start", FormatTs(start));
        cmd.Parameters.AddWithValue("$end", FormatTs(end));
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>[start, end] 闭区间条目，按 ts 升序（同 ts 按 id 升序）。</summary>
    public List<Entry> GetEntries(DateTime start, DateTime end)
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

    private static string FormatTs(DateTime dt) =>
        dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime ParseTs(string s) =>
        DateTime.ParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
