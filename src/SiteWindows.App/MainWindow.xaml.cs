using System.Windows;
using System.Windows.Input;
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

        Loaded += async (_, _) => await _vm.InitializeAsync();
    }

    private void OnDrawerMaskClick(object sender, MouseButtonEventArgs e) => _vm.IsDrawerOpen = false;
}
