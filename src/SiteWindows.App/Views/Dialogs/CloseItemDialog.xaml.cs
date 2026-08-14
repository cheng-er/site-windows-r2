using System.Windows;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Views.Dialogs;

public partial class CloseItemDialog
{
    public CloseItemDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：对日常提醒、现场问题或工作任务做正常或终止闭环；返回 DialogResult==true。</summary>
    public static bool Show(
        Services.IWriteHost host,
        ViewModels.ItemCardViewModel card,
        CloseMode mode = CloseMode.Normal)
    {
        var window = new CloseItemDialog();
        window.DataContext = new ViewModels.Dialogs.CloseItemDialogViewModel(host, card, r => window.Dismiss(r), mode);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
