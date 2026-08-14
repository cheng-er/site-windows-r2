using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B5：整窗内容区共用一个上下文，直接携带活 MainViewModel。</summary>
public sealed class BlazorAppContext
{
    public required MainViewModel App { get; init; }
    public RecordPhotoServing Photos { get; set; } = new();
}
