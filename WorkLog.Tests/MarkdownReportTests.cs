using WorkLog.Models;
using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// Char-exact (verbatim) assertions for the MarkdownReport.BuildMarkdown pure function.
/// Line endings are CRLF (\r\n) per the plan; each line including the last ends with \r\n.
/// </summary>
public class MarkdownReportTests
{
    private static Entry E(long id, DateTime ts, string content) =>
        new() { Id = id, Timestamp = ts, Content = content };

    [Fact]
    public void BuildMarkdown_MultiDayGroups_ExactOutput()
    {
        // 2026-07-27 = Monday, 2026-07-31 = Friday (2026-08-01 is Saturday)
        var entries = new List<Entry>
        {
            E(1, new DateTime(2026, 7, 31, 10, 0, 0), "周报输出"),
            E(2, new DateTime(2026, 7, 27, 14, 30, 0), "修复闪退 bug"),
            E(3, new DateTime(2026, 7, 27, 9, 5, 0), "完成需求评审"),
        };

        var markdown = MarkdownReport.BuildMarkdown(
            entries, "本周工作日志", "（2026-07-27 ~ 2026-08-02）");

        // Days without entries (07-28..07-30) must NOT produce group headers.
        var expected = string.Join("\r\n",
            "# 本周工作日志（2026-07-27 ~ 2026-08-02）",
            "共 3 条",
            "",
            "## 7月27日（周一）· 2 条",
            "- 09:05 完成需求评审",
            "- 14:30 修复闪退 bug",
            "## 7月31日（周五）· 1 条",
            "- 10:00 周报输出") + "\r\n";

        Assert.Equal(expected, markdown);
    }

    [Fact]
    public void BuildMarkdown_EmptyList_OnlyTitleAndZeroCount()
    {
        var markdown = MarkdownReport.BuildMarkdown(
            Array.Empty<Entry>(), "2026年7月工作日志", "");

        Assert.Equal("# 2026年7月工作日志\r\n共 0 条\r\n", markdown);
    }

    [Theory]
    [InlineData(2026, 7, 27, "周一")]
    [InlineData(2026, 7, 28, "周二")]
    [InlineData(2026, 7, 29, "周三")]
    [InlineData(2026, 7, 30, "周四")]
    [InlineData(2026, 7, 31, "周五")]
    [InlineData(2026, 8, 1, "周六")]
    [InlineData(2026, 8, 2, "周日")]
    public void BuildMarkdown_ChineseWeekday_AllSevenDays(int y, int m, int d, string weekday)
    {
        var entries = new List<Entry> { E(1, new DateTime(y, m, d, 8, 0, 0), "测试条目") };

        var markdown = MarkdownReport.BuildMarkdown(entries, "测试标题", "");

        Assert.Contains($"## {m}月{d}日（{weekday}）· 1 条", markdown);
        Assert.Contains($"- 08:00 测试条目", markdown);
    }

    [Fact]
    public void BuildMarkdown_UnsortedInput_SortedByDateThenTime()
    {
        var entries = new List<Entry>
        {
            E(1, new DateTime(2026, 7, 28, 23, 59, 0), "深夜条目"),
            E(2, new DateTime(2026, 7, 27, 0, 1, 0), "凌晨条目"),
            E(3, new DateTime(2026, 7, 27, 23, 59, 0), "次日边界"),
        };

        var markdown = MarkdownReport.BuildMarkdown(entries, "本周工作日志", "");

        var idxMorning = markdown.IndexOf("凌晨条目", StringComparison.Ordinal);
        var idxMidnight = markdown.IndexOf("次日边界", StringComparison.Ordinal);
        var idxDeepNight = markdown.IndexOf("深夜条目", StringComparison.Ordinal);
        Assert.True(idxMorning < idxMidnight && idxMidnight < idxDeepNight,
            "entries must be sorted ascending by (date, time) regardless of input order");
    }

    [Fact]
    public void BuildMarkdown_LineEndings_AreCrLfOnly()
    {
        var entries = new List<Entry> { E(1, new DateTime(2026, 7, 31, 9, 5, 0), "换行检查") };

        var markdown = MarkdownReport.BuildMarkdown(entries, "测试标题", "");

        Assert.Contains("\r\n", markdown);
        Assert.DoesNotContain("\n\n", markdown);
        // No bare LF outside of CRLF pairs (char-exact: every \n must be preceded by \r)
        for (int i = 0; i < markdown.Length; i++)
        {
            if (markdown[i] == '\n')
            {
                Assert.True(i > 0 && markdown[i - 1] == '\r', "every LF must be part of a CRLF pair");
            }
        }
    }

    [Fact]
    public void BuildMarkdown_SingleDay_SingleEntry_ExactOutput()
    {
        var entries = new List<Entry> { E(1, new DateTime(2026, 7, 31, 9, 5, 0), "需求评审") };

        var markdown = MarkdownReport.BuildMarkdown(entries, "本周工作日志", "（2026-07-27 ~ 2026-08-02）");

        Assert.Equal(
            "# 本周工作日志（2026-07-27 ~ 2026-08-02）\r\n" +
            "共 1 条\r\n" +
            "\r\n" +
            "## 7月31日（周五）· 1 条\r\n" +
            "- 09:05 需求评审\r\n", markdown);
    }

    // ---------------- BuildPlainText（汇总窗口"复制"用：无 markdown 标记） ----------------

    [Fact]
    public void BuildPlainText_MultiDayGroups_ExactOutput()
    {
        var entries = new List<Entry>
        {
            E(1, new DateTime(2026, 7, 31, 10, 0, 0), "周报输出"),
            E(2, new DateTime(2026, 7, 27, 14, 30, 0), "修复闪退 bug"),
            E(3, new DateTime(2026, 7, 27, 9, 5, 0), "完成需求评审"),
        };

        var text = MarkdownReport.BuildPlainText(
            entries, "本周工作日志", "（2026-07-27 ~ 2026-08-02）");

        var expected = string.Join("\r\n",
            "本周工作日志（2026-07-27 ~ 2026-08-02）",
            "共 3 条",
            "",
            "7月27日（周一）· 2 条",
            "09:05 完成需求评审",
            "14:30 修复闪退 bug",
            "7月31日（周五）· 1 条",
            "10:00 周报输出") + "\r\n";

        Assert.Equal(expected, text);
    }

    [Fact]
    public void BuildPlainText_EmptyList_OnlyTitleAndZeroCount()
    {
        var text = MarkdownReport.BuildPlainText(
            Array.Empty<Entry>(), "2026年7月工作日志", "");

        Assert.Equal("2026年7月工作日志\r\n共 0 条\r\n", text);
    }

    [Fact]
    public void BuildPlainText_UnsortedInput_SortedByDateThenTime()
    {
        var entries = new List<Entry>
        {
            E(1, new DateTime(2026, 7, 28, 23, 59, 0), "深夜条目"),
            E(2, new DateTime(2026, 7, 27, 0, 1, 0), "凌晨条目"),
            E(3, new DateTime(2026, 7, 27, 23, 59, 0), "次日边界"),
        };

        var text = MarkdownReport.BuildPlainText(entries, "本周工作日志", "");

        var idxMorning = text.IndexOf("凌晨条目", StringComparison.Ordinal);
        var idxMidnight = text.IndexOf("次日边界", StringComparison.Ordinal);
        var idxDeepNight = text.IndexOf("深夜条目", StringComparison.Ordinal);
        Assert.True(idxMorning < idxMidnight && idxMidnight < idxDeepNight,
            "entries must be sorted ascending by (date, time) regardless of input order");
    }

    [Fact]
    public void BuildPlainText_LineEndings_AreCrLfOnly()
    {
        var entries = new List<Entry> { E(1, new DateTime(2026, 7, 31, 9, 5, 0), "换行检查") };

        var text = MarkdownReport.BuildPlainText(entries, "测试标题", "");

        Assert.Contains("\r\n", text);
        Assert.DoesNotContain("#", text);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                Assert.True(i > 0 && text[i - 1] == '\r', "every LF must be part of a CRLF pair");
            }
        }
    }
}
