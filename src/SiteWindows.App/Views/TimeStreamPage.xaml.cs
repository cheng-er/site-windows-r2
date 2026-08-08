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
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ItemCardViewModel card })
        {
            card.OpenCommand?.Execute(card);
        }
    }
}
