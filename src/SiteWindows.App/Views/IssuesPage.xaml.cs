using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class IssuesPage : UserControl
{
    public IssuesPage()
    {
        InitializeComponent();
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        switch (sender)
        {
            case FrameworkElement { DataContext: IssueWallCardViewModel card }:
                card.OpenCommand?.Execute(card);
                break;
            case FrameworkElement { DataContext: OverdueRowViewModel row }:
                row.OpenCommand?.Execute(row);
                break;
            case FrameworkElement { DataContext: ClosedIssueRowViewModel closed }:
                closed.OpenCommand?.Execute(closed);
                break;
        }
    }
}
