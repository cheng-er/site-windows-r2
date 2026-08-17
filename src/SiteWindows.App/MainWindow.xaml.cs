using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private HwndSource? _source;

    public MainViewModel ViewModel => _vm;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        PreviewMouseDown += (_, _) => _ = _vm.EnsureDailyBackupAsync();
        PreviewKeyDown += (_, _) => _ = _vm.EnsureDailyBackupAsync();
        StateChanged += (_, _) => ApplyMaximizedPadding();
        ApplyMaximizedPadding();

        // 验收截图参数：--width / --height / --page（见 AppEnvironment）
        if (AppEnvironment.WindowWidth is { } w) Width = w;
        if (AppEnvironment.WindowHeight is { } h) Height = h;
        if (AppEnvironment.MaximizeWindow) WindowState = WindowState.Maximized;

        Loaded += async (_, _) =>
        {
            await _vm.InitializeAsync();
            // 验收截图：--scroll-bottom 把当前页滚到底（工作台底部三卡）
            if (AppEnvironment.ScrollBottom) ScrollCurrentPageToEnd();
        };
    }

    public void ActivateFromExternal()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        if (new WindowInteropHelper(this).Handle is { } handle && handle != nint.Zero)
            SetForegroundWindow(handle);
        Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _source?.RemoveHook(WindowMessageHook);
        _source = null;
        base.OnClosed(e);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(WindowMessageHook);
    }

    private nint WindowMessageHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == SingleInstanceService.ActivationMessage)
        {
            App.Current.ShowMainWindow();
            handled = true;
        }
        return nint.Zero;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // 兜底出口：模态弹窗开着时点关闭，先把嵌套消息循环撤掉，否则 PushFrame 无人 Complete
        // 就会一直转，窗口关了程序还在（v3.3 生产实测「无法退出」的那一半）。取消 = 按弃单处理。
        if (Ui.BlazorDialogHost.Current is { ActiveDialog: not null } dialogHost)
        {
            dialogHost.Cancel();
            e.Cancel = true;
            return;
        }

        if (App.Current.ExitRequested) return;
        e.Cancel = true;
        if (_vm.ExitOnClose)
            _ = App.Current.RequestExitAsync();
        else
            App.Current.HideMainWindow();
    }

    /// <summary>最大化无边框窗口会超出工作区四周各 7px（resize border），用内边距补偿。</summary>
    private void ApplyMaximizedPadding()
    {
        RootLayout.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaxRestoreClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>Nit 12：导航副作用走显式 Select()；IsSelected 只承担视觉状态。</summary>
    private void OnNavItemChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: ViewModels.NavItemViewModel nav })
            nav.Select();
    }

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
}
