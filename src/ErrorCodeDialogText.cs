using System;

namespace SubTimeRelogin;

/// <summary>
/// 识别标题界面的错误码弹框（90001 / 90002 / 90003，只有一个「确认」按钮）。
/// 排队提示「服务器繁忙，需要排队进行登录」虽然也是单按钮弹框，但按钮是「取消」，
/// 不能点，因此这里用错误码白名单严格区分。
/// </summary>
public static class ErrorCodeDialogText
{
    private static readonly string[] Codes = { "90001", "90002", "90003" };
    private static readonly string[] Deny = { "取消", "排队", "服务器繁忙" };

    /// <summary>文本里明确出现 90001/90002/90003 且不含禁用词时返回 true。</summary>
    public static bool IsErrorCodeDialog(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var hasCode = false;
        foreach (var code in Codes)
        {
            if (text.Contains(code, StringComparison.Ordinal))
            {
                hasCode = true;
                break;
            }
        }

        if (!hasCode) return false;

        foreach (var word in Deny)
        {
            if (text.Contains(word, StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
