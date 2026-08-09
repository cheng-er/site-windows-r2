using System.Windows;

namespace SiteWindows.App.Views.Dialogs;

public partial class CompleteItemDialog
{
    public CompleteItemDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    /// <summary>F3 静态入口：待补全事项确认入账；返回 DialogResult==true。</summary>
    public static bool Show(
        Services.IWriteHost host,
        ViewModels.ItemCardViewModel card,
        SiteWindows.Core.Models.AiPrefillSuggestion? suggestion = null)
    {
        var window = new CompleteItemDialog();
        window.DataContext = new ViewModels.Dialogs.CompletionPanelViewModel(
            host, card, r => window.Dismiss(r), suggestion);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }

    /// <summary>R1 编辑入口：卷宗抽屉只读化后，编辑走居中弹窗。</summary>
    public static bool ShowEdit(
        Services.IWriteHost host,
        ViewModels.ItemCardViewModel card)
    {
        var window = new CompleteItemDialog();
        window.DataContext = new ViewModels.Dialogs.CompletionPanelViewModel(
            host, card, r => window.Dismiss(r), null, "编辑事项");
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;
    }
}
