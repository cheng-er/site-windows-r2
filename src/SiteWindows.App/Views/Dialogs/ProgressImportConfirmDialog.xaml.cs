using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class ProgressImportConfirmDialog
{
    public ProgressImportConfirmDialog(int existingNodeCount)
    {
        InitializeComponent();
        DataContext = new ProgressImportConfirmViewModel(existingNodeCount);
    }

    public static bool Show(int existingNodeCount)
    {
        var window = new ProgressImportConfirmDialog(existingNodeCount);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Dismiss(false);

    private void OnConfirm(object sender, RoutedEventArgs e) => Dismiss(true);
}

public sealed record ProgressImportConfirmViewModel(int ExistingNodeCount);
