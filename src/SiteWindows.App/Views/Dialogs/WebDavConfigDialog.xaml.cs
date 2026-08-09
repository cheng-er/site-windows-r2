using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels.Dialogs;

namespace SiteWindows.App.Views.Dialogs;

public partial class WebDavConfigDialog
{
    public WebDavConfigDialog()
    {
        InitializeComponent();
    }

    public static bool Show(SyncConfigService service, IWriteHost host)
    {
        var vm = new WebDavConfigViewModel(service, host);
        var window = new WebDavConfigDialog { DataContext = vm };
        vm.PropertyChanged += OnVmPropertyChanged;
        window.Closed += (_, _) => vm.PropertyChanged -= OnVmPropertyChanged;
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;

        void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WebDavConfigViewModel.Saved) && vm.Saved)
                window.Dismiss(true);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    private void OnUsernameChanged(object sender, TextChangedEventArgs e)
    {
        if (DataContext is not WebDavConfigViewModel vm) return;
        vm.NewUsername = UsernameBox.Text;
        UsernamePlaceholder.Visibility = string.IsNullOrEmpty(UsernameBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WebDavConfigViewModel vm) return;
        vm.NewPassword = PasswordBox.Password;
        PasswordPlaceholder.Visibility = PasswordBox.SecurePassword.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
