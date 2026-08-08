using System.Windows;
using System.Windows.Controls;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class DossierDrawer : UserControl
{
    public DossierDrawer()
    {
        InitializeComponent();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this)?.DataContext is MainViewModel vm)
        {
            vm.IsDrawerOpen = false;
        }
    }
}
