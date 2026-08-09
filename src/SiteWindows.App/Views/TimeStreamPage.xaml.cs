using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class TimeStreamPage : UserControl
{
    public TimeStreamPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is TimeStreamViewModel oldVm) oldVm.ScrollTargetRequested -= OnScrollTargetRequested;
        if (e.NewValue is TimeStreamViewModel newVm) newVm.ScrollTargetRequested += OnScrollTargetRequested;
    }

    private void OnScrollTargetRequested()
    {
        if (DataContext is not TimeStreamViewModel vm) return;
        if (vm.ScrollTargetDay is not { } day) return;
        var target = SectionsList.Items.OfType<DaySectionViewModel>().FirstOrDefault(s => s.Date == day);
        if (target is null) return;
        if (SectionsList.ItemContainerGenerator.ContainerFromItem(target) is not FrameworkElement container) return;
        container.BringIntoView();
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ItemCardViewModel card })
        {
            card.OpenCommand?.Execute(card);
        }
    }
}
