using System.Windows.Controls;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class BlazorWorkbenchPage : UserControl
{
    private bool _wired;

    public BlazorWorkbenchPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Wire();
        Wire();
    }

    private void Wire()
    {
        if (_wired || DataContext is not BlazorWorkbenchViewModel vm) return;
        _wired = true;
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton(new BlazorWorkbenchContext { Workbench = vm.Workbench });
        WebView.Services = services.BuildServiceProvider();
        WebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(WorkbenchLive),
        });
    }
}
