using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class NewItemDialog
{
    public NewItemDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：presetType（issue/task/note）预选类型；返回 DialogResult==true。</summary>
    public static bool Show(Services.IWriteHost host, string? presetType = null)
    {
        var window = new NewItemDialog();
        var vm = new ViewModels.Dialogs.NewItemDialogViewModel(host, r => window.Dismiss(r));
        if (presetType is not null) vm.SelectedType = presetType;
        window.DataContext = vm;
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
