using System.ComponentModel;
using System.Threading;
using System.Windows.Controls;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class BlazorShellHost : UserControl
{
    private bool _wired;
    private RecordPhotoServing? _photos;
    private SettingsViewModel? _settings;

    public BlazorShellHost()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Wire();
        Wire();
    }

    private void Wire()
    {
        if (_wired || DataContext is not MainViewModel vm) return;
        _wired = true;
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        _photos = RecordPhotoServing.Create();
        var dialogHost = new BlazorDialogHost(Dispatcher);
        services.AddSingleton(dialogHost);
        services.AddSingleton(new BlazorAppContext { App = vm, Photos = _photos, IsDesktop = true });
        BlazorDialogHost.Current = dialogHost;
        AppInteraction.Current = new BlazorAppInteraction(new AppInteraction());
        WebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
        WebView.Services = services.BuildServiceProvider();
        WebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(AppShell),
        });
        vm.PropertyChanged += OnAppPropertyChanged;
        AttachRecurrence(vm);
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Settings) && DataContext is MainViewModel vm)
            AttachRecurrence(vm);
    }

    private void AttachRecurrence(MainViewModel vm)
    {
        if (_settings is not null)
            _settings.Recurrence.PropertyChanged -= OnRecurrencePropertyChanged;
        _settings = vm.Settings;
        if (_settings is null) return;
        _settings.Recurrence.PropertyChanged += OnRecurrencePropertyChanged;
        _ = _settings.Recurrence.LoadAsync(CancellationToken.None, includeSuggestion: false);
    }

    private void OnRecurrencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RecurrenceViewModel.IsFormVisible)) return;
        if (_settings is null || !_settings.Recurrence.IsFormVisible) return;
        Dispatcher.BeginInvoke(() => BlazorDialogHost.Current?.ShowModal(_settings.Recurrence));
    }

    private void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs args)
    {
        if (_photos is not { UsedVirtualHost: true }) return;
        // 每个根一个虚拟主机（根 0 = photos.app）。生产是双根，此前只能映射单根、
        // 多根退回 base64 且只内联前 24 张，第 25 张起是空框。
        for (var i = 0; i < _photos.DesktopPhotoRoots.Count; i++)
        {
            args.WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                RecordPhotoServing.VirtualHostFor(i),
                _photos.DesktopPhotoRoots[i],
                CoreWebView2HostResourceAccessKind.Allow);
        }
    }
}
