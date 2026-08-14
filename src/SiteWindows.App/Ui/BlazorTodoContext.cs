using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B3：把主窗创建的活 TodoViewModel 交给 Blazor 组件（同进程直引，无桥）。</summary>
public sealed class BlazorTodoContext
{
    public TodoViewModel? Todo { get; set; }
}