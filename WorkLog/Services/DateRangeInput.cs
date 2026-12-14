using System.Globalization;
using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>
/// 纯函数：自定义起止日期输入解析（汇总窗口「自定义」页签）。
/// 只接受 yyyy-MM-dd / yyyy-M-d（允许首尾空白），两端闭区间（结束日含当天 23:59:59.999）；
/// 开始不能晚于结束。失败时返回可直接 ShowToast 的中文错误文案。
/// </summary>
public static class DateRangeInput
{
    /// <summary>唯一格式说法（占位符/错误提示共用，避免 UI 上出现两种写法）。</summary>
    public const string FormatHint = "yyyy-MM-dd";

    private static readonly string[] AcceptedFormats = { "yyyy-MM-dd", "yyyy-M-d" };

    /// <summary>默认区间：本月 1 日 ~ 今天（打开尚未查询过的页签时不至于空着）。</summary>
    public static DateTimeRange Default(DateTime today)
    {
        var start = new DateTime(today.Year, today.Month, 1);
        return new DateTimeRange(start.Date, today.Date);
    }

    /// <summary>
    /// 解析起止日期文本。成功：range 为 [开始日 00:00:00, 结束日 23:59:59.999] 闭区间；
    /// 失败：range 为 default，error 为中文提示。
    /// </summary>
    public static bool TryParse(
        string? startText, string? endText, out DateTimeRange range, out string error)
    {
        range = default;
        error = string.Empty;
        if (!TryParseDay(startText, out var start))
        {
            error = $"开始日期格式不对，请用 {FormatHint}（例如 2026-03-01）";
            return false;
        }
        if (!TryParseDay(endText, out var end))
        {
            error = $"结束日期格式不对，请用 {FormatHint}（例如 2026-03-31）";
            return false;
        }
        if (start > end)
        {
            error = "开始日期不能晚于结束日期";
            return false;
        }
        range = new DateTimeRange(start.Date, end.Date.AddDays(1).AddMilliseconds(-1));
        return true;
    }

    private static bool TryParseDay(string? text, out DateTime day)
    {
        day = default;
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }
        return DateTime.TryParseExact(
            trimmed, AcceptedFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }
}
