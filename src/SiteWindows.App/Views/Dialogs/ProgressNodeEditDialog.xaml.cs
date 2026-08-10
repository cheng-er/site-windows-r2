using System.Windows;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Views.Dialogs;

public partial class ProgressNodeEditDialog
{
    public ProgressNodeEditDialog()
    {
        InitializeComponent();
    }

    public static bool Show(IProgressNodeWriter writer, ProgressNode? node = null)
    {
        var window = new ProgressNodeEditDialog();
        window.DataContext = new ProgressNodeEditDialogViewModel(
            writer,
            result => window.Dismiss(result),
            node);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);
}
