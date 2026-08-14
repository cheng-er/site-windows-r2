using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B1：把主窗创建的活 WorkbenchViewModel 交给 Blazor 组件（同进程直引，无桥）。</summary>
public sealed class BlazorWorkbenchContext
{
    public WorkbenchViewModel? Workbench { get; set; }
}
