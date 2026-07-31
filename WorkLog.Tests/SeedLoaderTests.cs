using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>SeedLoader（--seed 预置数据）测试：临时文件库、测试后删除（AGENTS.md 约定）。</summary>
public class SeedLoaderTests : IDisposable
{
    private readonly string _dbPath;
    private readonly EntryStore _store;

    public SeedLoaderTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "worklog-seed-" + Guid.NewGuid().ToString("N") + ".db");
        _store = new EntryStore(_dbPath);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = _dbPath + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public void Load_TwoSeparators_BothParsedAndWritten()
    {
        var json = "[{\"ts\":\"2026-07-25 09:00:00\",\"content\":\"space 分隔\"}," +
                   "{\"ts\":\"2026-07-25T14:30:00\",\"content\":\"T 分隔\"}]";

        var count = SeedLoader.Load(_store, json);

        Assert.Equal(2, count);
        var entries = _store.GetEntries(new DateTime(2026, 7, 25), new DateTime(2026, 7, 25, 23, 59, 59));
        Assert.Equal(2, entries.Count);
        Assert.Equal("space 分隔", entries[0].Content);
        Assert.Equal(new DateTime(2026, 7, 25, 9, 0, 0), entries[0].Timestamp);
        Assert.Equal("T 分隔", entries[1].Content);
        Assert.Equal(new DateTime(2026, 7, 25, 14, 30, 0), entries[1].Timestamp);
    }

    [Fact]
    public void Load_InvalidTsOrEmptyContent_Skipped()
    {
        var json = "[{\"ts\":\"not-a-date\",\"content\":\"坏时间\"}," +
                   "{\"ts\":\"2026-07-25 09:00:00\",\"content\":\"  \"}," +
                   "{\"ts\":\"2026-07-25 09:00:00\",\"content\":\"\"}," +
                   "{\"ts\":\"2026-07-25 10:00:00\",\"content\":\"有效\"}]";

        var count = SeedLoader.Load(_store, json);

        Assert.Equal(1, count);
        var entries = _store.GetEntries(new DateTime(2026, 7, 25), new DateTime(2026, 7, 25, 23, 59, 59));
        Assert.Equal("有效", Assert.Single(entries).Content);
    }

    [Fact]
    public void Load_CorruptJson_ReturnsZeroWithoutThrowing()
    {
        var count = SeedLoader.Load(_store, "{ this is not json ]");

        Assert.Equal(0, count);
        Assert.Empty(_store.GetToday());
    }

    [Fact]
    public void Load_EmptyArray_ReturnsZero()
    {
        Assert.Equal(0, SeedLoader.Load(_store, "[]"));
    }

    [Fact]
    public void LoadFromFile_WritesJsonItems()
    {
        var jsonPath = Path.Combine(Path.GetTempPath(), "worklog-seed-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(jsonPath, "[{\"ts\":\"2026-07-25 09:00:00\",\"content\":\"文件条目\"}]");

            var count = SeedLoader.LoadFromFile(_store, jsonPath);

            Assert.Equal(1, count);
            var entries = _store.GetEntries(new DateTime(2026, 7, 25), new DateTime(2026, 7, 25, 23, 59, 59));
            Assert.Equal("文件条目", Assert.Single(entries).Content);
        }
        finally
        {
            if (File.Exists(jsonPath))
            {
                File.Delete(jsonPath);
            }
        }
    }
}
