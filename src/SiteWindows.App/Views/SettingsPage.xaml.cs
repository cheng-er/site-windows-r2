using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.ViewModels;
using SiteWindows.App.Views.Dialogs;

namespace SiteWindows.App.Views;

public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is SettingsViewModel oldVm)
            oldVm.Recurrence.PropertyChanged -= OnRecurrencePropertyChanged;
        if (e.NewValue is SettingsViewModel newVm)
        {
            newVm.Recurrence.PropertyChanged += OnRecurrencePropertyChanged;
            _ = newVm.Recurrence.LoadAsync(System.Threading.CancellationToken.None, includeSuggestion: false);
        }
    }

    private void OnRecurrencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RecurrenceViewModel.IsFormVisible)) return;
        if (DataContext is not SettingsViewModel vm) return;
        if (vm.Recurrence.IsFormVisible)
            RecurrenceDialog.Show(vm.Recurrence);
    }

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
