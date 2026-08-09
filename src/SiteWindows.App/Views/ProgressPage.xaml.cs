using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class ProgressPage : UserControl
{
    public ProgressPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (BodyScroll is not null)
            BodyScroll.SizeChanged += (_, _) => UpdateTrackWidth();
        UpdateTrackWidth();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ProgressViewModel oldVm)
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
        if (e.NewValue is ProgressViewModel newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            UpdateTrackWidth();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProgressViewModel.TimeTicks) or nameof(ProgressViewModel.Rows))
            Dispatcher.BeginInvoke(UpdateTrackWidth);
    }

    private void UpdateTrackWidth()
    {
        if (DataContext is not ProgressViewModel vm || BodyScroll is null) return;
        vm.UpdateTimelineTrackWidth(Math.Max(0, BodyScroll.ActualWidth));
    }

    private void OnBodyScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (HeaderScroll is null) return;
        HeaderScroll.ScrollToHorizontalOffset(BodyScroll.HorizontalOffset);
    }
}
