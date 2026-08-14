using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class NewItemDialog
{
    public NewItemDialog()
    {
        InitializeComponent();
        CardRoot.MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 120);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：presetType 接受旧 issue/task/note 与五类 canonical type；返回 DialogResult==true。</summary>
    public static bool Show(
        Services.IWriteHost host,
        string? presetType = null,
        Services.NewItemPrefill? prefill = null)
    {
        var window = new NewItemDialog();
        var vm = new ViewModels.Dialogs.NewItemDialogViewModel(host, r => window.Dismiss(r), prefill);
        if (presetType is not null) vm.SelectedType = presetType;
        window.DataContext = vm;
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        try
        {
            return window.ShowDialog() == true;
        }
        finally
        {
            vm.Dispose();
        }
    }
}
