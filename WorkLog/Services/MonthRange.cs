using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>纯函数：本月范围 = 当月 1 日 00:00:00 ~ 月末 23:59:59.999（不依赖数据库）。</summary>
public static class MonthRange
{
    public static DateTimeRange Get(DateTime today)
    {
        var first = new DateTime(today.Year, today.Month, 1);
        return new DateTimeRange(first, first.AddMonths(1).AddMilliseconds(-1));
    }
}
