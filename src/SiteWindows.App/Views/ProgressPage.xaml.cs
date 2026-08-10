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
        SyncGanttHScroll();
    }

    private void SyncGanttHScroll()
    {
        if (GanttHScroll is null || BodyScroll is null) return;
        var viewport = BodyScroll.ViewportWidth;
        var extent = BodyScroll.ExtentWidth;
        var overflow = extent - viewport;
        if (overflow > 1)
        {
            GanttHScroll.Minimum = 0;
            GanttHScroll.Maximum = overflow;
            GanttHScroll.ViewportSize = viewport;
            GanttHScroll.LargeChange = viewport;
            GanttHScroll.SmallChange = 48;
            GanttHScroll.Value = BodyScroll.HorizontalOffset;
            GanttHScroll.Visibility = Visibility.Visible;
        }
        else
        {
            GanttHScroll.Value = 0;
            BodyScroll.ScrollToHorizontalOffset(0);
            GanttHScroll.Visibility = Visibility.Collapsed;
        }
    }

    private void OnGanttHScroll(
        object sender,
        System.Windows.Controls.Primitives.ScrollEventArgs e)
    {
        BodyScroll?.ScrollToHorizontalOffset(e.NewValue);
    }

    private void OnBodyScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0)
            SyncGanttHScroll();
        if (HeaderScroll is not null)
            HeaderScroll.ScrollToHorizontalOffset(BodyScroll.HorizontalOffset);
        if (GanttHScroll is not null && GanttHScroll.Visibility == Visibility.Visible)
            GanttHScroll.Value = BodyScroll.HorizontalOffset;
    }
}
