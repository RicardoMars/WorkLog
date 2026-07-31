using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>纯函数：本周范围 = 本周一 00:00:00 ~ 周日 23:59:59.999（不依赖数据库）。</summary>
public static class WeekRange
{
    public static DateTimeRange Get(DateTime today)
    {
        // DayOfWeek: Sunday=0 ... Saturday=6 → 距本周一的偏移 = (dayOfWeek + 6) % 7
        var monday = today.Date.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return new DateTimeRange(monday, monday.AddDays(7).AddMilliseconds(-1));
    }
}
