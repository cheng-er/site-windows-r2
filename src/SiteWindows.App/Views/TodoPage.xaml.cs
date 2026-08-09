using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class TodoPage : UserControl
{
    public TodoPage()
    {
        InitializeComponent();
    }

    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        switch (sender)
        {
            case FrameworkElement { DataContext: TodoRowViewModel row }:
                row.OpenCommand?.Execute(row);
                break;
            case FrameworkElement { DataContext: CompletedRowViewModel done }:
                done.OpenCommand?.Execute(done);
                break;
        }
    }
}
