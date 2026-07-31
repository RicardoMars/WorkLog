using WorkLog.Models;
using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>WeekRange / MonthRange / TodayRange 纯函数测试（不依赖数据库）。
/// 口径：周 = 本周一 00:00:00 ~ 周日 23:59:59.999；月 = 当月 1 日 00:00:00 ~ 月末 23:59:59.999。</summary>
public class RangeTests
{
    // ---------- WeekRange ----------

    [Fact]
    public void WeekRange_Monday_ReturnsThatMondaysWeek()
    {
        // 2026-08-03 是周一
        var range = WeekRange.Get(new DateTime(2026, 8, 3));
        Assert.Equal(new DateTime(2026, 8, 3, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 8, 9, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void WeekRange_Sunday_ReturnsTheWeekEndingOnThatSunday()
    {
        // 2026-08-02 是周日：本周 = 7/27(周一) ~ 8/2(周日)
        var range = WeekRange.Get(new DateTime(2026, 8, 2));
        Assert.Equal(new DateTime(2026, 7, 27, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 8, 2, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void WeekRange_MidWeek_ReturnsSameWeekAsMonday()
    {
        // 周三 2026-08-05 与周一 2026-08-03 同一周
        var range = WeekRange.Get(new DateTime(2026, 8, 5));
        Assert.Equal(WeekRange.Get(new DateTime(2026, 8, 3)), range);
    }

    [Fact]
    public void WeekRange_CrossMonthWeek_MondayInPreviousMonthBelongsToThisWeek()
    {
        // 2026-07-27 是周一（跨月周：7/27 ~ 8/2），从月末任一天算必须归到该周
        var range = WeekRange.Get(new DateTime(2026, 7, 29));
        Assert.Equal(new DateTime(2026, 7, 27, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 8, 2, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void WeekRange_YearBoundary_MondayMayBeInPreviousYear()
    {
        // 2026-01-01 是周四 → 本周一 2025-12-29（上年），周日 2026-01-04
        var range = WeekRange.Get(new DateTime(2026, 1, 1));
        Assert.Equal(new DateTime(2025, 12, 29, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 1, 4, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void WeekRange_StartIsMondayMidnight_EndIsSunday235959_999()
    {
        var range = WeekRange.Get(new DateTime(2026, 8, 3));
        Assert.Equal(0, range.Start.Hour);
        Assert.Equal(0, range.Start.Minute);
        Assert.Equal(0, range.Start.Second);
        Assert.Equal(0, range.Start.Millisecond);
        Assert.Equal(23, range.End.Hour);
        Assert.Equal(59, range.End.Minute);
        Assert.Equal(59, range.End.Second);
        Assert.Equal(999, range.End.Millisecond);
        // 周日 23:59:59.999 严格早于下周一 00:00:00
        Assert.True(range.End < new DateTime(2026, 8, 10, 0, 0, 0));
    }

    // ---------- MonthRange ----------

    [Fact]
    public void MonthRange_RegularMonth_FirstDayToLastDay()
    {
        var range = MonthRange.Get(new DateTime(2026, 7, 15));
        Assert.Equal(new DateTime(2026, 7, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 7, 31, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void MonthRange_LeapFebruary_EndsOnFeb29()
    {
        // 2028 是闰年
        var range = MonthRange.Get(new DateTime(2028, 2, 10));
        Assert.Equal(new DateTime(2028, 2, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2028, 2, 29, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void MonthRange_NonLeapFebruary_EndsOnFeb28()
    {
        // 2026 不是闰年
        var range = MonthRange.Get(new DateTime(2026, 2, 10));
        Assert.Equal(new DateTime(2026, 2, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 2, 28, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void MonthRange_December_EndsOnDec31()
    {
        var range = MonthRange.Get(new DateTime(2026, 12, 31));
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void MonthRange_StartIsFirstDayMidnight()
    {
        var range = MonthRange.Get(new DateTime(2026, 7, 31));
        Assert.Equal(0, range.Start.Hour);
        Assert.Equal(0, range.Start.Minute);
        Assert.Equal(0, range.Start.Second);
        Assert.Equal(0, range.Start.Millisecond);
    }

    // ---------- TodayRange ----------

    [Fact]
    public void TodayRange_StartsTodayMidnight_EndsToday235959_999()
    {
        var range = EntryStore.TodayRange();
        Assert.Equal(DateTime.Today, range.Start);
        Assert.Equal(DateTime.Today.AddDays(1).AddMilliseconds(-1), range.End);
    }
}
