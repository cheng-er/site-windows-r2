using System.ComponentModel;
using System.Windows;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views.Dialogs;

public partial class RecurrenceDialog
{
    public RecurrenceDialog()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss(false);

    public static bool Show(RecurrenceViewModel vm)
    {
        var window = new RecurrenceDialog();
        vm.PropertyChanged += OnVmPropertyChanged;
        window.DataContext = vm;
        window.Closed += (_, _) => vm.PropertyChanged -= OnVmPropertyChanged;
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window.ShowDialog() == true;

        void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(RecurrenceViewModel.IsFormVisible) && !vm.IsFormVisible)
                window.Dismiss(true);
        }
    }
}
