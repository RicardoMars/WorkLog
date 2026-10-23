using System.Text;
using WorkLog.Models;

namespace WorkLog.Services;

/// <summary>
/// Pure markdown report builder — no file system access (all I/O lives in the caller).
/// Output uses CRLF (\r\n) line endings (Windows) per plan; every line including the last
/// is terminated with \r\n.
/// </summary>
public static class MarkdownReport
{
    // DateTime.DayOfWeek: Sunday = 0 .. Saturday = 6
    private static readonly string[] WeekdayNames = { "日", "一", "二", "三", "四", "五", "六" };

    /// <summary>
    /// Builds a weekly/monthly report:
    ///   # {title}{dateLabel}
    ///   共 {N} 条
    ///   (blank line)
    ///   ## {M月d日（周X）}· {n} 条
    ///   - {HH:mm} {content}
    /// Days without entries produce no group header; an empty list yields only the title
    /// and "共 0 条". Groups are ordered by date ascending, entries within a day by time
    /// ascending (input order is not relied upon).
    /// </summary>
    /// <param name="entries">Entries to render (never mutated).</param>
    /// <param name="title">Base title, e.g. "本周工作日志" or "2026年7月工作日志".</param>
    /// <param name="dateLabel">Date suffix appended directly to the title, e.g. "（2026-07-27 ~ 2026-08-02）" (may be empty).</param>
    /// <param name="includeYear">Search results span arbitrary years: prefix group headers with the year.</param>
    public static string BuildMarkdown(
        IEnumerable<Entry> entries, string title, string dateLabel, bool includeYear = false)
    {
        var ordered = entries.OrderBy(e => e.Timestamp).ToArray();

        var sb = new StringBuilder();
        sb.Append("# ").Append(title).Append(dateLabel).Append("\r\n");
        sb.Append("共 ").Append(ordered.Length).Append(" 条").Append("\r\n");

        if (ordered.Length == 0)
        {
            return sb.ToString();
        }

        sb.Append("\r\n");

        foreach (var day in ordered.GroupBy(e => e.Timestamp.Date))
        {
            sb.Append("## ");
            if (includeYear)
            {
                sb.Append(day.Key.Year).Append("年");
            }
            sb.Append(day.Key.Month).Append("月").Append(day.Key.Day)
              .Append("日（周").Append(WeekdayNames[(int)day.Key.DayOfWeek]).Append("）")
              .Append("· ").Append(day.Count()).Append(" 条").Append("\r\n");

            foreach (var entry in day)
            {
                sb.Append("- ").Append(entry.Timestamp.ToString("HH:mm")).Append(' ').Append(entry.Content).Append("\r\n");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds a plain-text variant of the same report (no markdown markers), used by the
    /// summary window's clipboard copy: identical ordering/grouping/CRLF semantics as
    /// <see cref="BuildMarkdown"/>, but lines read exactly as displayed:
    ///   {title}{dateLabel}
    ///   共 {N} 条
    ///   (blank line)
    ///   {M月d日（周X）}· {n} 条
    ///   {HH:mm} {content}
    /// Empty input yields only the title and "共 0 条".
    /// </summary>
    public static string BuildPlainText(
        IEnumerable<Entry> entries, string title, string dateLabel, bool includeYear = false)
    {
        var ordered = entries.OrderBy(e => e.Timestamp).ToArray();

        var sb = new StringBuilder();
        sb.Append(title).Append(dateLabel).Append("\r\n");
        sb.Append("共 ").Append(ordered.Length).Append(" 条").Append("\r\n");

        if (ordered.Length == 0)
        {
            return sb.ToString();
        }

        sb.Append("\r\n");

        foreach (var day in ordered.GroupBy(e => e.Timestamp.Date))
        {
            if (includeYear)
            {
                sb.Append(day.Key.Year).Append("年");
            }
            sb.Append(day.Key.Month).Append("月").Append(day.Key.Day)
              .Append("日（周").Append(WeekdayNames[(int)day.Key.DayOfWeek]).Append("）")
              .Append("· ").Append(day.Count()).Append(" 条").Append("\r\n");

            foreach (var entry in day)
            {
                sb.Append(entry.Timestamp.ToString("HH:mm")).Append(' ').Append(entry.Content).Append("\r\n");
            }
        }

        return sb.ToString();
    }
}
