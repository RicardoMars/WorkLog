namespace WorkLog.Models;

/// <summary>工作日志条目（id/ts/content 三列，无编辑、无分类字段）。</summary>
public class Entry
{
    public long Id { get; set; }

    /// <summary>本地时间（yyyy-MM-dd HH:mm:ss 秒精度，来自 SQLite TEXT 存储）。</summary>
    public DateTime Timestamp { get; set; }

    public string Content { get; set; } = string.Empty;
}
