using System.Windows;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App;

public partial class App : System.Windows.Application
{
    private readonly List<ToastAction> _pendingToastActions = [];
    private SingleInstanceService? _singleInstance;
    private TrayIconService? _tray;
    private MainWindow? _shell;
    private System.Windows.Threading.DispatcherTimer? _secondaryToastExitTimer;
    private bool _exitStarted;
    private CancellationTokenSource? _exitEscalation;
    private bool _startedInBackground;

    public new static App Current => (App)System.Windows.Application.Current;
    public bool ExitRequested { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            var settings = new AppSettingsService();
            ThemeService.Apply(settings.ThemeMode);
            ThemeService.ApplySidebar(settings.ThemeMode, settings.SidebarDark);
        }
        catch (Exception ex)
        {
            try
            {
                ThemeService.Apply(ThemeService.Light);
            }
            catch (Exception fallbackException)
            {
                DiagnosticLog.Default.Write("theme", $"主题浅色回退失败：{fallbackException.Message}");
            }
            DiagnosticLog.Default.Write("theme", $"主题初始化失败，已回退浅色：{ex.Message}");
        }
        WindowsNotificationService.Initialize();

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.TryAcquire())
        {
            if (WindowsNotificationService.WasCurrentProcessToastActivated())
            {
                _secondaryToastExitTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(5),
                };
                _secondaryToastExitTimer.Tick += (_, _) => Shutdown();
                _secondaryToastExitTimer.Start();
                WindowsNotificationService.Activated += ForwardToastToPrimary;
            }
            else
            {
                SingleInstanceService.SignalPrimaryInstance();
                Shutdown();
            }
            return;
        }
        _singleInstance.ActivationRequested += OnInstanceActivation;
        WindowsNotificationService.Activated += OnToastActivated;

        AppThread.Dispatcher = Dispatcher;
        _shell = new MainWindow();
        MainWindow = _shell;
        _shell.ViewModel.Initialized += OnViewModelInitialized;
        _shell.ViewModel.TrayAttentionChanged += attention => _tray?.SetAttention(attention);
        _shell.ViewModel.DesktopSyncStatusChanged += snapshot => _tray?.SetSyncing(snapshot.IsSyncing);

        _tray = new TrayIconService(
            _shell.ViewModel.GetMiniPanelEntriesAsync,
            id => RunOnUiAsync(() => ShowMainAndOpenItemAsync(id)),
            () => Dispatcher.Invoke(ShowMainWindow),
            () => RunOnUiAsync(() => _shell.ViewModel.SyncNowWithOutcomeAsync()),
            () => RunOnUiAsync(RequestExitAsync));

        _startedInBackground = AppEnvironment.StartInBackground;
        if (_startedInBackground)
        {
            _shell.ShowActivated = false;
            _shell.ShowInTaskbar = false;
            _shell.Opacity = 0;
        }
        _shell.Show();
    }

    public void ShowMainWindow()
    {
        if (_shell is null) return;
        _startedInBackground = false;
        _shell.Opacity = 1;
        _shell.ShowActivated = true;
        _ = _shell.ViewModel.EnsureDailyBackupAsync();
        _tray?.CloseMiniPanel();
        _shell.ShowInTaskbar = true;
        _shell.Show();
        _shell.ActivateFromExternal();
    }

    public void HideMainWindow()
    {
        if (_shell is null) return;
        _shell.ShowInTaskbar = false;
        _shell.Hide();
    }

    public async Task ShowMainAndOpenItemAsync(string itemId)
    {
        ShowMainWindow();
        if (_shell is not null) await _shell.ViewModel.OpenItemAsync(itemId);
    }

    public async Task RequestExitAsync()
    {
        if (_exitStarted)
        {
            // 第二次请求 = 用户等不下去了：取消在途步骤并立即强制退出。
            _exitEscalation?.Cancel();
            ForceExit("用户再次请求退出");
            return;
        }

        _exitStarted = true;
        ExitRequested = true;
        WindowsNotificationService.Activated -= OnToastActivated;
        _exitEscalation = new CancellationTokenSource();

        ShutdownReport? report = null;
        try
        {
            if (_shell is not null)
                report = await _shell.ViewModel.StopDesktopServicesAsync(_exitEscalation.Token);
        }
        catch (Exception exception)
        {
            // 编排本身出错不能阻塞退出；照常往下走收尾。
            DiagnosticLog.Default.Write("exit", $"关停编排异常：{exception.Message}");
        }

        // 托盘留到这里才释放：等待期间用户仍要能再点一次退出以升级为强制。
        _tray?.Dispose();
        _tray = null;

        if (report is not null) DiagnosticLog.Default.Write("exit", $"关停结果：{report.Summary}");

        if (report?.ForceRequired == true)
        {
            ForceExit("未收尾步骤：" + string.Join("、", report.Unfinished.Select(outcome => outcome.Name)));
            return;
        }

        try
        {
            await RemoteHost.StopAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("exit", $"远程宿主停止失败：{ex.Message}");
        }
        _shell?.Close();
        Shutdown();
    }

    /// <summary>
    /// CR-022：最终强制路径。安全性依据：所有库写入都经写门单事务、库为 WAL +
    /// synchronous=NORMAL，中途终止只会丢掉未完成的工作，下次打开自动回滚，不会损坏库。
    /// </summary>
    private static void ForceExit(string reason)
    {
        DiagnosticLog.Default.Write("exit", $"强制退出：{reason}");
        Environment.Exit(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private void OnViewModelInitialized()
    {
        if (_shell is null) return;
        if (_startedInBackground)
        {
            _startedInBackground = false;
            _shell.Hide();
            _shell.Opacity = 1;
            _shell.ShowActivated = true;
        }
        _tray?.SetAttention(_shell.ViewModel.HasTrayAttention);
        foreach (var action in _pendingToastActions.ToArray())
            _ = DispatchToastActionAsync(action);
        _pendingToastActions.Clear();
        _ = StartRemoteHostObservedAsync();
    }

    private async Task StartRemoteHostObservedAsync()
    {
        try
        {
            if (_shell is null) return;
            await RemoteHost.StartIfConfiguredAsync(_shell.ViewModel);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("remote", $"远程宿主启动失败：{ex.Message}");
        }
    }

    private void OnToastActivated(ToastAction action) => _ = DispatchToastActionAsync(action);

    private async Task DispatchToastActionAsync(ToastAction action)
    {
        try
        {
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => DispatchToastActionAsync(action)).Task.Unwrap();
                return;
            }
            if (_shell?.ViewModel.IsInitialized is not true)
            {
                _pendingToastActions.Add(action);
                return;
            }
            await HandleToastActionAsync(action);
        }
        catch (Exception ex)
        {
            if (_shell is null) return;
            ShowMainWindow();
            _shell.ViewModel.ReportDesktopActionRejected($"通知动作失败，未确认任何写入：{ex.Message}");
        }
    }

    private void OnInstanceActivation(string payload) => _ = DispatchInstanceActivationAsync(payload);

    private async Task DispatchInstanceActivationAsync(string payload)
    {
        try
        {
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => DispatchInstanceActivationAsync(payload)).Task.Unwrap();
                return;
            }
            if (WindowsNotificationService.TryDeserialize(payload, out var action) && action is not null)
            {
                if (_shell?.ViewModel.IsInitialized is not true)
                    _pendingToastActions.Add(action);
                else
                    await HandleToastActionAsync(action);
                return;
            }
            ShowMainWindow();
        }
        catch (Exception ex)
        {
            if (_shell is null) return;
            ShowMainWindow();
            _shell.ViewModel.ReportDesktopActionRejected($"外部激活失败：{ex.Message}");
        }
    }

    private void ForwardToastToPrimary(ToastAction action)
    {
        WindowsNotificationService.Activated -= ForwardToastToPrimary;
        _secondaryToastExitTimer?.Stop();
        if (!SingleInstanceService.SignalPrimaryInstance(WindowsNotificationService.Serialize(action)))
        {
            System.Windows.MessageBox.Show(
                "通知动作未能送达正在运行的工程管理窗口，请从主窗口重试。未执行任何写入。",
                "工程管理",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        Dispatcher.InvokeAsync(Shutdown);
    }

    private async Task HandleToastActionAsync(ToastAction action)
    {
        if (_shell is null) return;
        if (!string.Equals(action.SourceToken, AppEnvironment.DataSourceToken, StringComparison.Ordinal))
        {
            ShowMainWindow();
            _shell.ViewModel.ReportDesktopActionRejected(
                "这条通知来自另一份数据库，已阻止打开或写入。请在当前数据中重新查找事项。");
            return;
        }
        switch (action.Kind)
        {
            case ToastActionKind.Open:
                await ShowMainAndOpenItemAsync(action.ItemId);
                break;
            case ToastActionKind.Postpone:
                await _shell.ViewModel.PostponeFromToastAsync(action.ItemId, action.DelayKind);
                break;
            case ToastActionKind.Complete:
                await ShowMainAndOpenItemAsync(action.ItemId);
                await _shell.ViewModel.CompleteFromToastAsync(action.ItemId);
                break;
        }
    }

    private Task RunOnUiAsync(Func<Task> action)
    {
        if (Dispatcher.CheckAccess()) return action();
        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.CheckAccess()) return action();
        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }
}
