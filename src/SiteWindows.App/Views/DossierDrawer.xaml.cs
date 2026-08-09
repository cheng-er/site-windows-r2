using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    private void OnPhotoClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PhotoViewModel photo } && photo.Exists)
        {
            try
            {
                Process.Start(new ProcessStartInfo(photo.FullPath) { UseShellExecute = true });
            }
            catch
            {
                // 打开失败静默忽略
            }
        }
    }
}
