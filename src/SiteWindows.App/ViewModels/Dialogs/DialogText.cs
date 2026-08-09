namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>弹窗共用的小文本工具（副标题取首行、标签切分）。</summary>
internal static class DialogText
{
    /// <summary>副标题口径：取事项首行，超 40 字截断加省略号（05 界面规格）。</summary>
    public static string FirstLine(string? text, int max = 40)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Trim();
        var idx = line.IndexOfAny(['\r', '\n']);
        if (idx >= 0) line = line[..idx];
        return line.Length > max ? line[..max] + "…" : line;
    }
}
