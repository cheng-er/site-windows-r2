using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class CloseItemDialog
{
    public CloseItemDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：对 issue/task 做完成闭环；返回 DialogResult==true。</summary>
    public static bool Show(Services.IWriteHost host, ViewModels.ItemCardViewModel card)
    {
        var window = new CloseItemDialog();
        window.DataContext = new ViewModels.Dialogs.CloseItemDialogViewModel(host, card, r => window.Dismiss(r));
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
