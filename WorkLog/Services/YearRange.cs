using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>
/// 纯函数：年份范围与年份游标（不依赖数据库）。
/// Get：任意一天所在年的闭区间（1 月 1 日 00:00:00 ~ 12 月 31 日 23:59:59.999）；
/// Shift/CanAdvance/Label/FileStamp：汇总窗口「按年」页签浏览/导出任意年（与 MonthRange 同风格，
/// 口径全部集中在这里，UI 只负责渲染）。
/// </summary>
public static class YearRange
{
    public static DateTimeRange Get(DateTime anyDay)
    {
        var first = FirstDay(anyDay);
        return new DateTimeRange(first, first.AddYears(1).AddMilliseconds(-1));
    }

    /// <summary>归一到该年 1 月 1 日 00:00:00（游标比较只关心年份）。</summary>
    public static DateTime FirstDay(DateTime anyDay) => new(anyDay.Year, 1, 1);

    /// <summary>年份游标平移（已在 1 月 1 日，不存在月末钳制问题，跨年安全）。</summary>
    public static DateTime Shift(DateTime year, int delta) => FirstDay(year).AddYears(delta);

    /// <summary>能否往后翻：只有已过去的年份可前进（当前年/未来年禁用，避免翻进空年）。</summary>
    public static bool CanAdvance(DateTime year, DateTime today) => FirstDay(year) < FirstDay(today);

    /// <summary>UI 标题用：2026年。</summary>
    public static string Label(DateTime year) => $"{year.Year}年";

    /// <summary>导出文件名用：2026。</summary>
    public static string FileStamp(DateTime year) => year.Year.ToString();
}
