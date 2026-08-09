using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;

namespace SiteWindows.App.Views.Dialogs;

public partial class AuditLogDialog
{
    public AuditLogDialog()
    {
        InitializeComponent();
    }

    public static bool Show(IAuditLogStore store, IWriteHost host)
    {
        var window = new AuditLogDialog { DataContext = new AuditLogViewModel(store, host) };
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    private void OnFromDateChanged(object sender, TextChangedEventArgs e)
    {
        FromDatePlaceholder.Visibility = string.IsNullOrEmpty(FromDateBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnToDateChanged(object sender, TextChangedEventArgs e)
    {
        ToDatePlaceholder.Visibility = string.IsNullOrEmpty(ToDateBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnKeywordChanged(object sender, TextChangedEventArgs e)
    {
        KeywordPlaceholder.Visibility = string.IsNullOrEmpty(KeywordBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
