using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B4：把主窗创建的活 SettingsViewModel 交给 Blazor 组件（同进程直引，无桥）。</summary>
public sealed class BlazorSettingsContext
{
    public SettingsViewModel? Settings { get; set; }
}