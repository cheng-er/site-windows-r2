using System.Windows;

namespace SiteWindows.App.Views;

/// <summary>F0/F1 阶段各占位交互的统一弹窗（ESC/关闭按钮可关）。</summary>
public partial class PlaceholderWindow : Window
{
    public PlaceholderWindow(string title, string message)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
    }

    private void OnOk(object sender, RoutedEventArgs e) => Close();

    public static void Show(string title, string message)
    {
        var window = new PlaceholderWindow(title, message)
        {
            Owner = Application.Current?.MainWindow,
        };
        window.ShowDialog();
    }
}
