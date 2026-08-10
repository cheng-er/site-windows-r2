using System.Windows;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Views.Dialogs;

public partial class ProgressImportResultDialog
{
    public ProgressImportResultDialog()
    {
        InitializeComponent();
    }

    public static void Show(ProgressImportResult result)
    {
        var window = new ProgressImportResultDialog { DataContext = result };
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        window.ShowDialog();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(true);
}
