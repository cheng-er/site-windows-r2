using System.ComponentModel;
using System.Threading;
using System.Windows.Controls;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Views.Dialogs;

namespace SiteWindows.App.Views;

public partial class BlazorSettingsPage : UserControl
{
    private bool _wired;
    private SettingsViewModel? _settings;

    public BlazorSettingsPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            AttachRecurrence();
            Wire();
        };
        AttachRecurrence();
        Wire();
    }

    private void AttachRecurrence()
    {
        if (_settings is not null)
            _settings.Recurrence.PropertyChanged -= OnRecurrencePropertyChanged;
        _settings = DataContext is BlazorSettingsViewModel vm ? vm.Settings : null;
        if (_settings is null) return;
        _settings.Recurrence.PropertyChanged += OnRecurrencePropertyChanged;
        _ = _settings.Recurrence.LoadAsync(CancellationToken.None, includeSuggestion: false);
    }

    private void OnRecurrencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RecurrenceViewModel.IsFormVisible)) return;
        if (_settings is null || !_settings.Recurrence.IsFormVisible) return;
        Dispatcher.BeginInvoke(() => RecurrenceDialog.Show(_settings.Recurrence));
    }

    private void Wire()
    {
        if (_wired || DataContext is not BlazorSettingsViewModel vm) return;
        _wired = true;
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton(new BlazorSettingsContext { Settings = vm.Settings });
        WebView.Services = services.BuildServiceProvider();
        WebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(SettingsLive),
        });
    }
}