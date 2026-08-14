using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class PromoteDialog
{
    public PromoteDialog()
    {
        InitializeComponent();
        CardRoot.MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 120);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：工作记录或现场事实升格为任务；返回 DialogResult==true。</summary>
    public static bool Show(Services.IWriteHost host, ViewModels.ItemCardViewModel card)
    {
        var window = new PromoteDialog();
        window.DataContext = new ViewModels.Dialogs.PromoteDialogViewModel(host, card, r => window.Dismiss(r));
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
