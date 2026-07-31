namespace WorkLog.Models;

/// <summary>闭区间 [Start, End]，End 含 23:59:59.999 等边界（value type，可直接相等比较）。</summary>
public readonly record struct DateTimeRange(DateTime Start, DateTime End);
