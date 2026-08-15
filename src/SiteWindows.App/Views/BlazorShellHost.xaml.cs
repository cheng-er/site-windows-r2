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
using SiteWindows.App.Views.Dialogs;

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
        services.AddSingleton(new BlazorAppContext { App = vm, Photos = _photos });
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
        Dispatcher.BeginInvoke(() => BlazorDialogHost.Current?.ShowModal(_settings.Recurrence)
            ?? RecurrenceDialog.Show(_settings.Recurrence));
    }

    private void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs args)
    {
        if (_photos is not { UsedVirtualHost: true, PhotoRoot: { } root }) return;
        args.WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            RecordPhotoServing.VirtualHost, root, CoreWebView2HostResourceAccessKind.Allow);
    }
}
