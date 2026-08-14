using System.Windows.Controls;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class BlazorRecordPage : UserControl
{
    private bool _wired;
    private RecordPhotoServing? _photos;

    public BlazorRecordPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Wire();
        Wire();
    }

    private void Wire()
    {
        if (_wired || DataContext is not BlazorRecordViewModel vm) return;
        _wired = true;
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        _photos = RecordPhotoServing.Create();
        services.AddSingleton(new BlazorRecordContext { Stream = vm.Stream, Photos = _photos });
        WebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
        WebView.Services = services.BuildServiceProvider();
        WebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(RecordLive),
        });
    }

    private void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs args)
    {
        if (_photos is not { UsedVirtualHost: true, PhotoRoot: { } root }) return;
        args.WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            RecordPhotoServing.VirtualHost, root, CoreWebView2HostResourceAccessKind.Allow);
    }
}
