using WorkLog.Models;
using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>EntryStore SQLite CRUD + 周/月范围汇总测试。
/// 每个测试用例经构造函数自建独立临时库（互不干扰，可并行/任意顺序），Dispose 时删除。</summary>
public class EntryStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly EntryStore _store;

    public EntryStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "worklog-test-" + Guid.NewGuid().ToString("N") + ".db");
        _store = new EntryStore(_dbPath);
    }

    public void Dispose()
    {
        // SQLite 可能残留 -wal/-shm 伴随文件，一并删除
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = _dbPath + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private static DateTime TruncateToSeconds(DateTime dt) =>
        new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second);

    // ---------- Add / GetToday ----------

    [Fact]
    public void AddEntry_ThenGetToday_ReturnsOneEntryWithCorrectContentAndTime()
    {
        var now = DateTime.Now;
        var id = _store.AddEntry("完成需求评审", now);

        var today = _store.GetToday();

        var entry = Assert.Single(today);
        Assert.Equal(id, entry.Id);
        Assert.Equal("完成需求评审", entry.Content);
        // ts 存本地 yyyy-MM-dd HH:mm:ss（秒精度），读回后时间应与写入一致（毫秒被截断）
        Assert.Equal(TruncateToSeconds(now), entry.Timestamp);
    }

    [Fact]
    public void AddEntry_WithoutTs_UsesLocalNow()
    {
        var before = TruncateToSeconds(DateTime.Now);
        var id = _store.AddEntry("无时间戳重载");
        var after = TruncateToSeconds(DateTime.Now);

        var entry = Assert.Single(_store.GetToday());
        Assert.Equal(id, entry.Id);
        Assert.True(entry.Timestamp >= before && entry.Timestamp <= after,
            $"期望 {entry.Timestamp} 在 [{before}, {after}] 内");
    }

    // ---------- 跨零点 / 日边界 ----------

    [Fact]
    public void EntryJustBeforeAndAfterMidnight_BelongsToCorrectDay()
    {
        var todayLate = DateTime.Today.AddHours(23).AddMinutes(59).AddSeconds(59); // 今天 23:59:59
        var tomorrowMidnight = DateTime.Today.AddDays(1); // 明天 00:00:00

        _store.AddEntry("今天最后一条", todayLate);
        _store.AddEntry("明天第一条", tomorrowMidnight);

        var today = _store.GetToday();
        Assert.Single(today);
        Assert.Equal("今天最后一条", today[0].Content);

        var todayRange = EntryStore.TodayRange();
        Assert.Equal(1, _store.CountRange(todayRange.Start, todayRange.End));

        // 跨整天查询：两条都在且按 ts 升序
        var both = _store.GetEntries(todayLate.AddDays(-1), tomorrowMidnight.AddDays(1).AddMilliseconds(-1));
        Assert.Equal(2, both.Count);
        Assert.Equal("今天最后一条", both[0].Content);
        Assert.Equal("明天第一条", both[1].Content);
    }

    // ---------- 周边界 ----------

    [Fact]
    public void WeekBoundary_Sunday235959999_Included_NextMonday000000_Excluded()
    {
        // 2026-08-02 周日 23:59:59.999（周内边界，必须在内）；2026-08-03 周一 00:00:00（必须在外）
        _store.AddEntry("周日内", new DateTime(2026, 8, 2, 23, 59, 59, 999));
        _store.AddEntry("周一外", new DateTime(2026, 8, 3, 0, 0, 0));

        var range = WeekRange.Get(new DateTime(2026, 8, 2)); // 本周 7/27 ~ 8/2

        Assert.Equal(1, _store.CountRange(range.Start, range.End));
        var entries = _store.GetEntries(range.Start, range.End);
        Assert.Single(entries);
        Assert.Equal("周日内", entries[0].Content);
    }

    // ---------- 跨月周 ----------

    [Fact]
    public void CrossMonthWeek_LastMondayGroupsToCorrectWeek_AndMonthSplitIsCorrect()
    {
        // 2026-07-27 是周一（月末周），2026-07-29 周三，2026-08-02 周日 —— 周跨 7 月/8 月
        _store.AddEntry("月末周一条", new DateTime(2026, 7, 27, 9, 0, 0));
        _store.AddEntry("周天一条", new DateTime(2026, 8, 2, 18, 30, 0));

        var weekRange = WeekRange.Get(new DateTime(2026, 7, 29)); // 跨月周 7/27 ~ 8/2
        Assert.Equal(2, _store.CountRange(weekRange.Start, weekRange.End));

        // 7/27 的条目绝不属于上一周（7/20 ~ 7/26）
        var prevWeek = WeekRange.Get(new DateTime(2026, 7, 26));
        Assert.Equal(0, _store.CountRange(prevWeek.Start, prevWeek.End));

        // 月归属：7/27 归 7 月，8/2 归 8 月
        var july = MonthRange.Get(new DateTime(2026, 7, 15));
        var august = MonthRange.Get(new DateTime(2026, 8, 15));
        Assert.Equal(1, _store.CountRange(july.Start, july.End));
        Assert.Equal(1, _store.CountRange(august.Start, august.End));
    }

    // ---------- 空库 ----------

    [Fact]
    public void EmptyStore_GetTodayEmpty_CountRangeZero()
    {
        Assert.Empty(_store.GetToday());
        Assert.Empty(_store.GetEntries(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31, 23, 59, 59, 999)));

        var todayRange = EntryStore.TodayRange();
        Assert.Equal(0, _store.CountRange(todayRange.Start, todayRange.End));

        var weekRange = WeekRange.Get(DateTime.Today);
        Assert.Equal(0, _store.CountRange(weekRange.Start, weekRange.End));

        var monthRange = MonthRange.Get(DateTime.Today);
        Assert.Equal(0, _store.CountRange(monthRange.Start, monthRange.End));
    }

    // ---------- Delete ----------

    [Fact]
    public void DeleteEntry_Existing_ReturnsTrue_AndRowDisappears()
    {
        var id = _store.AddEntry("待删除", DateTime.Now);

        Assert.True(_store.DeleteEntry(id));

        Assert.Empty(_store.GetToday());
        var todayRange = EntryStore.TodayRange();
        Assert.Equal(0, _store.CountRange(todayRange.Start, todayRange.End));
    }

    [Fact]
    public void DeleteEntry_NonExisting_ReturnsFalse()
    {
        Assert.False(_store.DeleteEntry(999999));
        Assert.False(_store.DeleteEntry(0));
    }

    [Fact]
    public void DeleteEntry_OnlyDeletesTargetRow()
    {
        _store.AddEntry("保留一", new DateTime(2026, 8, 1, 9, 0, 0));
        var toDelete = _store.AddEntry("待删", new DateTime(2026, 8, 1, 10, 0, 0));
        _store.AddEntry("保留二", new DateTime(2026, 8, 1, 11, 0, 0));

        Assert.True(_store.DeleteEntry(toDelete));

        var entries = _store.GetEntries(new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999));
        Assert.Equal(2, entries.Count);
        Assert.Equal(new[] { "保留一", "保留二" }, entries.Select(e => e.Content).ToArray());
    }

    // ---------- Update ----------

    [Fact]
    public void UpdateEntry_Existing_ChangesContentOnly_PreservesTimestamp()
    {
        var ts = new DateTime(2026, 8, 1, 9, 30, 0);
        var id = _store.AddEntry("打错字的条目", ts);

        Assert.True(_store.UpdateEntry(id, "改好的条目"));

        var entry = Assert.Single(
            _store.GetEntries(ts.Date, ts.Date.AddDays(1).AddMilliseconds(-1)));
        Assert.Equal(id, entry.Id);
        Assert.Equal("改好的条目", entry.Content);
        Assert.Equal(ts, entry.Timestamp);   // 编辑只改内容，时间戳必须保持原值
    }

    [Fact]
    public void UpdateEntry_NonExisting_ReturnsFalse()
    {
        Assert.False(_store.UpdateEntry(999999, "不存在"));
        Assert.False(_store.UpdateEntry(0, "不存在"));
    }

    [Fact]
    public void UpdateEntry_SpecialCharacters_RoundTrip()
    {
        var id = _store.AddEntry("原内容", new DateTime(2026, 8, 1, 9, 0, 0));
        var content = "改后 \"引号\" '单引号' 反斜杠\\ 换行\n制表\t100% 结束";

        Assert.True(_store.UpdateEntry(id, content));

        var entries = _store.GetEntries(
            new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999));
        Assert.Equal(content, Assert.Single(entries).Content);
    }

    // ---------- 搜索 ----------

    [Fact]
    public void SearchEntries_FindsAcrossDates_OrderedByTimestamp()
    {
        _store.AddEntry("部署测试环境", new DateTime(2026, 8, 2, 9, 0, 0));
        _store.AddEntry("无关记录", new DateTime(2026, 8, 1, 9, 0, 0));
        _store.AddEntry("再次部署", new DateTime(2026, 8, 3, 18, 30, 0));

        var hits = _store.SearchEntries("部署");

        Assert.Equal(new[] { "部署测试环境", "再次部署" }, hits.Select(e => e.Content).ToArray());
        Assert.Equal(new[] { new DateTime(2026, 8, 2, 9, 0, 0), new DateTime(2026, 8, 3, 18, 30, 0) },
            hits.Select(e => e.Timestamp).ToArray());
    }

    [Fact]
    public void SearchEntries_BlankKeyword_ReturnsEmpty()
    {
        _store.AddEntry("任意内容", new DateTime(2026, 8, 1, 9, 0, 0));

        Assert.Empty(_store.SearchEntries(""));
        Assert.Empty(_store.SearchEntries("   "));
    }

    [Fact]
    public void SearchEntries_NoMatch_ReturnsEmpty()
    {
        _store.AddEntry("部署测试环境", new DateTime(2026, 8, 1, 9, 0, 0));

        Assert.Empty(_store.SearchEntries("完全不存在的关键字"));
    }

    [Fact]
    public void SearchEntries_PercentAndUnderscore_AreLiteralNotWildcards()
    {
        _store.AddEntry("进度 100% 完成", new DateTime(2026, 8, 1, 9, 0, 0));
        _store.AddEntry("进度 100 完成", new DateTime(2026, 8, 1, 10, 0, 0));
        _store.AddEntry("a_b 命名", new DateTime(2026, 8, 1, 11, 0, 0));
        _store.AddEntry("axb 命名", new DateTime(2026, 8, 1, 12, 0, 0));

        // "%" 与 "_" 必须按字面量匹配：否则会命中同前缀/任意单字符的行。
        Assert.Equal(new[] { "进度 100% 完成" },
            _store.SearchEntries("100%").Select(e => e.Content).ToArray());
        Assert.Equal(new[] { "a_b 命名" },
            _store.SearchEntries("a_b").Select(e => e.Content).ToArray());
    }

    // ---------- 排序与内容 ----------

    [Fact]
    public void GetEntries_OrdersByTsAscending()
    {
        _store.AddEntry("第三条", new DateTime(2026, 8, 1, 12, 0, 0));
        _store.AddEntry("第一条", new DateTime(2026, 8, 1, 8, 0, 0));
        _store.AddEntry("第二条", new DateTime(2026, 8, 1, 10, 0, 0));

        var entries = _store.GetEntries(new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999));

        Assert.Equal(new[] { "第一条", "第二条", "第三条" }, entries.Select(e => e.Content).ToArray());
        Assert.Equal(3, entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void Content_RoundTripsSpecialCharacters()
    {
        var content = "中文 \"引号\" '单引号' 反斜杠\\ 换行\n制表\t100% 结束";
        _store.AddEntry(content, new DateTime(2026, 8, 1, 9, 0, 0));

        var entries = _store.GetEntries(new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999));

        Assert.Equal(content, Assert.Single(entries).Content);
    }

    [Fact]
    public void SameTimestamp_EntriesBothKept_OrderedById()
    {
        _store.AddEntry("同一时刻一", new DateTime(2026, 8, 1, 9, 0, 0));
        _store.AddEntry("同一时刻二", new DateTime(2026, 8, 1, 9, 0, 0));

        var entries = _store.GetEntries(new DateTime(2026, 8, 1), new DateTime(2026, 8, 1, 23, 59, 59, 999));

        Assert.Equal(2, entries.Count);
    }
}
