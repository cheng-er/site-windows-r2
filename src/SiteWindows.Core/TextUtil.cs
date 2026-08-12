namespace SiteWindows.Core;

/// <summary>
/// Nit 9：首行取文的唯一来源（此前 App/Core 各定义一份、语义互不一致）。
/// 返回第一条非空行的 Trim 结果；空文本或无内容行返回 ""——占位符由调用方自行决定。
/// </summary>
public static class TextUtil
{
    public static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return "";
    }
}
