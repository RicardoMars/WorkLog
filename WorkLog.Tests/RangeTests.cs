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

    // ---------- 月游标（汇总"按月"页签：任意年/月浏览） ----------

    [Fact]
    public void FirstDay_AnyDayInMonth_NormalizesToFirstMidnight()
    {
        var first = MonthRange.FirstDay(new DateTime(2026, 7, 31, 23, 59, 59, 999));
        Assert.Equal(new DateTime(2026, 7, 1, 0, 0, 0), first);
    }

    [Fact]
    public void Shift_ForwardFrom31st_DoesNotOverflow()
    {
        // 先在 1 日上再 +1 月 = 2/1；直接对 1/31 AddMonths 会先钳到 2/28 再进位错月份
        Assert.Equal(new DateTime(2026, 2, 1), MonthRange.Shift(new DateTime(2026, 1, 31), 1));
    }

    [Fact]
    public void Shift_BackwardAcrossYear_GoesToDecemberOfPreviousYear()
    {
        Assert.Equal(new DateTime(2025, 12, 1), MonthRange.Shift(new DateTime(2026, 1, 15), -1));
    }

    [Fact]
    public void Shift_ForwardAcrossYear_GoesToJanuaryOfNextYear()
    {
        Assert.Equal(new DateTime(2027, 1, 1), MonthRange.Shift(new DateTime(2026, 12, 1), 1));
    }

    [Fact]
    public void Shift_Zero_KeepsSameMonthNormalized()
    {
        Assert.Equal(new DateTime(2026, 7, 1), MonthRange.Shift(new DateTime(2026, 7, 15), 0));
    }

    [Fact]
    public void CanAdvance_CurrentMonth_False()
    {
        Assert.False(MonthRange.CanAdvance(new DateTime(2026, 7, 1), new DateTime(2026, 7, 20)));
    }

    [Fact]
    public void CanAdvance_PastMonth_True()
    {
        Assert.True(MonthRange.CanAdvance(new DateTime(2026, 6, 30), new DateTime(2026, 7, 20)));
    }

    [Fact]
    public void CanAdvance_FutureMonth_False()
    {
        Assert.False(MonthRange.CanAdvance(new DateTime(2026, 8, 1), new DateTime(2026, 7, 20)));
    }

    [Fact]
    public void Label_UsesChineseYearMonthWithoutPadding()
    {
        Assert.Equal("2026年11月", MonthRange.Label(new DateTime(2026, 11, 15)));
        Assert.Equal("2026年1月", MonthRange.Label(new DateTime(2026, 1, 1)));
    }

    [Fact]
    public void FileStamp_ZeroPadsMonth()
    {
        Assert.Equal("2026-01", MonthRange.FileStamp(new DateTime(2026, 1, 5)));
        Assert.Equal("2026-12", MonthRange.FileStamp(new DateTime(2026, 12, 31)));
    }

    [Fact]
    public void Get_ArbitraryPastMonth_RangeMatchesThatMonth()
    {
        // 从上个月一直往前翻也能取到正确区间：2026-07 - 17 个月 = 2025-02（非闰年 28 天）
        var month = MonthRange.Shift(new DateTime(2026, 7, 15), -17);
        var range = MonthRange.Get(month);
        Assert.Equal(new DateTime(2025, 2, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2025, 2, 28, 23, 59, 59, 999), range.End);
    }

    // ---------- 年游标（汇总「按年」页签：任意年浏览/导出） ----------

    [Fact]
    public void YearRange_RegularYear_Jan1ToDec31()
    {
        var range = YearRange.Get(new DateTime(2026, 7, 15));
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void YearRange_AnyDayInYear_SameRange()
    {
        Assert.Equal(YearRange.Get(new DateTime(2026, 1, 1)), YearRange.Get(new DateTime(2026, 12, 31)));
    }

    [Fact]
    public void YearRange_LeapYear_StillEndsOnDec31()
    {
        var range = YearRange.Get(new DateTime(2028, 2, 29));
        Assert.Equal(new DateTime(2028, 1, 1), range.Start);
        Assert.Equal(new DateTime(2028, 12, 31, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void YearRange_Shift_ForwardAndBackwardAcrossYear()
    {
        Assert.Equal(new DateTime(2027, 1, 1), YearRange.Shift(new DateTime(2026, 12, 31), 1));
        Assert.Equal(new DateTime(2025, 1, 1), YearRange.Shift(new DateTime(2026, 1, 1), -1));
    }

    [Fact]
    public void YearRange_CanAdvance_CurrentYear_False()
    {
        Assert.False(YearRange.CanAdvance(new DateTime(2026, 1, 1), new DateTime(2026, 12, 10)));
    }

    [Fact]
    public void YearRange_CanAdvance_PastYear_True()
    {
        Assert.True(YearRange.CanAdvance(new DateTime(2025, 1, 1), new DateTime(2026, 1, 1)));
    }

    [Fact]
    public void YearRange_CanAdvance_FutureYear_False()
    {
        Assert.False(YearRange.CanAdvance(new DateTime(2027, 1, 1), new DateTime(2026, 12, 10)));
    }

    [Fact]
    public void YearRange_LabelAndFileStamp()
    {
        Assert.Equal("2026年", YearRange.Label(new DateTime(2026, 5, 1)));
        Assert.Equal("2026", YearRange.FileStamp(new DateTime(2026, 5, 1)));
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
