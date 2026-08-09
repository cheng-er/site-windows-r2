using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // 验收截图参数：--width / --height / --page（见 AppEnvironment）
        if (AppEnvironment.WindowWidth is { } w) Width = w;
        if (AppEnvironment.WindowHeight is { } h) Height = h;

        Loaded += async (_, _) =>
        {
            await _vm.InitializeAsync();
            // 验收截图：--scroll-bottom 把当前页滚到底（工作台底部三卡）
            if (AppEnvironment.ScrollBottom) ScrollCurrentPageToEnd();
        };
    }

    private void OnDrawerMaskClick(object sender, MouseButtonEventArgs e) => _vm.IsDrawerOpen = false;

    private void ScrollCurrentPageToEnd()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (FindScrollViewer(PageHost) is { } scroller) scroller.ScrollToEnd();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        }
        return null;
    }
}
