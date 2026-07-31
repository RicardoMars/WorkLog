using System.Globalization;
using System.IO;
using System.Text.Json;

namespace WorkLog.Services;

/// <summary>
/// --seed 预置数据加载（todo 10 在 App.OnStartup 装配：解析调试参数 --seed &lt;json路径&gt;，
/// 最先执行、在单实例检查之前；本类独立可测，todo 7 经临时驱动验证）。
/// json 形如 [{"ts":"2026-07-25 09:00:00","content":"上周条目"},...]：
/// ts 为本地 yyyy-MM-dd HH:mm:ss（容错 'T' 分隔符，DateTime.TryParse 解析）；
/// 逐条 EntryStore.AddEntry(content, ts) 写入，返回实际写入条数。
/// </summary>
public static class SeedLoader
{
    private sealed class SeedItem
    {
        public string? Ts { get; set; }
        public string? Content { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>从 json 文本解析并写入；返回写入条数。
    /// 损坏 JSON → 0 条（不抛异常，由调用方记录日志）；缺失/非法 ts、空 content 的条目跳过。</summary>
    public static int Load(EntryStore store, string jsonText)
    {
        List<SeedItem> items;
        try
        {
            items = JsonSerializer.Deserialize<List<SeedItem>>(jsonText, JsonOptions) ?? new List<SeedItem>();
        }
        catch (JsonException)
        {
            // 预置数据是调试辅助：解析失败不阻断正常启动，写入 0 条即可。
            return 0;
        }

        int count = 0;
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Content))
            {
                continue;
            }
            // 容错两种分隔符（"2026-07-25 09:00:00" 与 "2026-07-25T09:00:00"），
            // 均按本地时间解析；解析失败跳过该条。
            if (!DateTime.TryParse(item.Ts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts))
            {
                continue;
            }
            store.AddEntry(item.Content.Trim(), ts);
            count++;
        }
        return count;
    }

    /// <summary>从文件读取 json 并写入；文件缺失抛 IOException（由调用方处置）。</summary>
    public static int LoadFromFile(EntryStore store, string path)
    {
        return Load(store, File.ReadAllText(path));
    }
}
