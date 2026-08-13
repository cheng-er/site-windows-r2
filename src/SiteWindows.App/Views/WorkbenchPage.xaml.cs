using System.Windows.Controls;
using System.Windows.Input;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class WorkbenchPage : UserControl
{
    public WorkbenchPage()
    {
        InitializeComponent();
    }

    private void OnReminderRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { DataContext: ReminderItemViewModel item })
            item.OpenCommand?.Execute(item);
    }

    private void OnCompletionRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { DataContext: CompletionItemViewModel item })
            item.OpenCommand?.Execute(item);
    }
}
