using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>
/// 纯函数：月份范围与月份游标（不依赖数据库）。
/// Get：任意一天所在月的闭区间（1 日 00:00:00 ~ 月末 23:59:59.999）；
/// FirstDay/Shift/CanAdvance/Label/FileStamp：汇总窗口"按月"页签浏览任意年/月的游标运算
/// （UI 只负责渲染，口径全部在这里，便于单测）。
/// </summary>
public static class MonthRange
{
    public static DateTimeRange Get(DateTime today)
    {
        var first = FirstDay(today);
        return new DateTimeRange(first, first.AddMonths(1).AddMilliseconds(-1));
    }

    /// <summary>归一到该月 1 日 00:00:00（游标比较只关心年月，不关心日/时）。</summary>
    public static DateTime FirstDay(DateTime anyDay) => new(anyDay.Year, anyDay.Month, 1);

    /// <summary>
    /// 月份游标平移：先归一到 1 日再 AddMonths——31 日输入与跨年（1 月 ←→ 12 月）
    /// 都不会被 AddMonths 的"月末钳制"带到错误的月份。
    /// </summary>
    public static DateTime Shift(DateTime month, int delta) => FirstDay(month).AddMonths(delta);

    /// <summary>能否往后翻：只有已过去的月份可前进（当前月/未来月禁用，避免翻进空月）。</summary>
    public static bool CanAdvance(DateTime month, DateTime today) => FirstDay(month) < FirstDay(today);

    /// <summary>UI 标题用：2026年11月（月份不补零，与"2026年11月汇总"读法一致）。</summary>
    public static string Label(DateTime month) => $"{month.Year}年{month.Month}月";

    /// <summary>导出文件名用：2026-11（补零，保证文件名字典序 = 时间序）。</summary>
    public static string FileStamp(DateTime month) => $"{month.Year}-{month.Month:00}";
}
