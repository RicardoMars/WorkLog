using WorkLog.Models;
using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// DateRangeInput 纯函数测试（汇总「自定义」页签的起止日期解析，不依赖数据库）。
/// 口径：两端闭区间，开始日 00:00:00 ~ 结束日 23:59:59.999；开始不得晚于结束。
/// </summary>
public class DateRangeInputTests
{
    [Fact]
    public void TryParse_ValidRange_ReturnsInclusiveInterval()
    {
        var ok = DateRangeInput.TryParse("2026-03-01", "2026-03-31", out var range, out var error);
        Assert.True(ok);
        Assert.Equal(string.Empty, error);
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 3, 31, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void TryParse_SameDay_IsThatSingleDay()
    {
        var ok = DateRangeInput.TryParse("2026-08-02", "2026-08-02", out var range, out _);
        Assert.True(ok);
        Assert.Equal(new DateTime(2026, 8, 2, 0, 0, 0), range.Start);
        Assert.Equal(new DateTime(2026, 8, 2, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void TryParse_TrimsAndAcceptsNonPaddedParts()
    {
        var ok = DateRangeInput.TryParse("  2026-3-5 ", "2026-3-6  ", out var range, out _);
        Assert.True(ok);
        Assert.Equal(new DateTime(2026, 3, 5), range.Start);
        Assert.Equal(new DateTime(2026, 3, 6, 23, 59, 59, 999), range.End);
    }

    [Fact]
    public void TryParse_EmptyStart_ReturnsStartError()
    {
        var ok = DateRangeInput.TryParse("", "2026-03-31", out var range, out var error);
        Assert.False(ok);
        Assert.Equal(default, range);
        Assert.Contains("开始日期", error);
    }

    [Fact]
    public void TryParse_InvalidEnd_ReturnsEndError()
    {
        var ok = DateRangeInput.TryParse("2026-03-01", "2026-02-30", out _, out var error);
        Assert.False(ok);
        Assert.Contains("结束日期", error);
    }

    [Fact]
    public void TryParse_StartAfterEnd_ReturnsOrderError()
    {
        var ok = DateRangeInput.TryParse("2026-04-01", "2026-03-31", out _, out var error);
        Assert.False(ok);
        Assert.Equal("开始日期不能晚于结束日期", error);
    }

    [Fact]
    public void TryParse_WrongSeparator_Rejected()
    {
        Assert.False(DateRangeInput.TryParse("2026/03/01", "2026-03-31", out _, out _));
        Assert.False(DateRangeInput.TryParse("2026-03-01", "31-03-2026", out _, out _));
    }

    [Fact]
    public void Default_StartsAtMonthFirst_EndsToday()
    {
        var today = new DateTime(2026, 7, 15, 9, 30, 0);
        var range = DateRangeInput.Default(today);
        Assert.Equal(new DateTime(2026, 7, 1), range.Start);
        Assert.Equal(new DateTime(2026, 7, 15), range.End);
    }
}
