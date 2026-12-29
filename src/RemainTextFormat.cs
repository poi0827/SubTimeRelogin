using System;
using System.Globalization;
using System.Text;

namespace SubTimeRelogin;

/// <summary>
/// 国服角色选择界面原生文本（_CharaSelectRemain）形如：
///   「剩余天数: 0天　剩余时长: 666分钟」
/// 这里把「剩余时长: N分钟」换算成「天 / 小时 / 分」格式，其余文字原样保留。
/// </summary>
public static class RemainTextFormat
{
    private const string DurationLabel = "剩余时长";

    /// <summary>把原生文本里的「剩余时长: N分钟」改写成 天/小时/分；没有匹配则原样返回（null 也返回 null）。</summary>
    public static string? FormatNative(string? native)
    {
        if (string.IsNullOrEmpty(native)) return native;

        // 找到「剩余时长」后面的第一段「N分钟」。
        var labelIndex = native.IndexOf(DurationLabel, StringComparison.Ordinal);
        if (labelIndex < 0) return native;

        var i = labelIndex + DurationLabel.Length;
        // 跳过冒号（全角/半角）和空白。
        while (i < native.Length && (native[i] == ':' || native[i] == '：' || native[i] == ' ' || native[i] == '\u3000')) i++;
        var digitsStart = i;
        while (i < native.Length && native[i] >= '0' && native[i] <= '9') i++;
        if (i == digitsStart) return native;

        var digitsEnd = i;
        while (i < native.Length && (native[i] == ' ' || native[i] == '\u3000')) i++;
        if (i + 2 > native.Length || native[i] != '分' || native[i + 1] != '钟') return native;

        if (!long.TryParse(native.Substring(digitsStart, digitsEnd - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            return native;

        var formatted = FormatMinutes(minutes);
        return native.Substring(0, digitsStart) + formatted + native.Substring(i + 2);
    }

    /// <summary>把总分钟数格式化为「X天Y小时Z分」（省略为 0 的段；全为 0 时显示「0分」）。</summary>
    public static string FormatMinutes(long totalMinutes)
    {
        if (totalMinutes <= 0) return "0分";

        var days = totalMinutes / 1440;
        var hours = totalMinutes % 1440 / 60;
        var mins = totalMinutes % 60;

        var sb = new StringBuilder();
        if (days > 0) sb.Append(days).Append('天');
        if (hours > 0) sb.Append(hours).Append("小时");
        if (mins > 0 || sb.Length == 0) sb.Append(mins).Append('分');
        return sb.ToString();
    }
}
