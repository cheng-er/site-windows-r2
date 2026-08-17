using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B5：整窗内容区共用一个上下文，直接携带活 MainViewModel。</summary>
public sealed class BlazorAppContext
{
    public required MainViewModel App { get; init; }
    public RecordPhotoServing Photos { get; set; } = new();
    /// <summary>
    /// CR-098：桌面 WebView 为 true，远程电路为 false。只有桌面响应 VM 侧的"到所在页"预选
    /// （托盘/提示点进来）；远程窗口按裁定 2 各自导航，不被桌面的动作拽走。
    /// </summary>
    public bool IsDesktop { get; init; }
}
