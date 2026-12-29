using System;
using System.Globalization;

namespace SubTimeRelogin;

/// <summary>时间显示格式工具（独立无依赖，便于测试）。</summary>
public static class TimeFormat
{
    /// <summary>格式化为「X天Y小时Z分W秒」，空值显示「无」，非正值归零。</summary>
    public static string FormatRemaining(TimeSpan? remaining)
    {
        if (remaining is null) return "无";
        var span = remaining.Value;
        if (span <= TimeSpan.Zero) return "0天0小时0分0秒";

        var days = (int)span.TotalDays;
        return string.Create(CultureInfo.InvariantCulture,
            $"{days}天{span.Hours}小时{span.Minutes}分{span.Seconds}秒");
    }
}
