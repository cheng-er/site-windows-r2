using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class PostponeDialog
{
    public PostponeDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：推迟提醒三档；返回 DialogResult==true。</summary>
    public static bool Show(Services.IWriteHost host, ViewModels.ItemCardViewModel card)
    {
        var window = new PostponeDialog();
        window.DataContext = new ViewModels.Dialogs.PostponeDialogViewModel(host, card, r => window.Dismiss(r));
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
