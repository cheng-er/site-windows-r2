using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class SettingsPage : UserControl
{
    public SettingsPage() => InitializeComponent();

    private void OnAiKeyChanged(object sender, RoutedEventArgs e)
    {
        AiKeyPlaceholder.Visibility = AiKeyBox.SecurePassword.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnSaveAi(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.AiKeyInput = AiKeyBox.Password;
        await vm.SaveAiAsync();
        AiKeyBox.Clear();
    }

    private async void OnTestAi(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.AiKeyInput = AiKeyBox.Password;
        await vm.TestAiAsync();
        AiKeyBox.Clear();
    }
}
