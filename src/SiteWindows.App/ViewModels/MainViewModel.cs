using System.Collections.ObjectModel;
using System.IO;
using System.Net.Sockets;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>左侧导航项：图标 + 名称 + 计数角标（U1）。</summary>
public sealed class NavItemViewModel : ViewModelBase
{
    private readonly Action<NavItemViewModel> _onSelected;

    public NavItemViewModel(string key, string title, Geometry icon, Action<NavItemViewModel> onSelected)
    {
        Key = key;
        Title = title;
        Icon = icon;
        _onSelected = onSelected;
    }

    public string Key { get; }
    public string Title { get; }
    public Geometry Icon { get; }

    private string _countText = "";
    public string CountText
    {
        get => _countText;
        set => Set(ref _countText, value);
    }

    private bool _isHot;
    public bool IsHot
    {
        get => _isHot;
        set => Set(ref _isHot, value);
    }

    private bool _isSelected;
    /// <summary>纯视觉状态（由 ShowPage 统一维护）；导航副作用只在显式 Select() 里发生。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        internal set => Set(ref _isSelected, value);
    }

    /// <summary>Nit 12：显式导航入口 —— 用户点击与程序切页都经这里，副作用不再藏在 IsSelected 赋值里。</summary>
    public void Select() => _onSelected(this);
}

/// <summary>F0 空壳页（F2/F3 交付的六页）。</summary>
public sealed class PlaceholderPageViewModel
{
    public required string Title { get; init; }
    public required string MilestoneNote { get; init; }
}

/// <summary>
/// 主窗骨架（U1）：三组八项导航 + 顶栏（页名/日期/立即同步/新建）+ 页切换 +
/// 卷宗抽屉宿主 + 栏底同步状态点。Core 只读查询的唯一消费方；
/// F3 起兼作 IWriteHost：唯一写入口门面 + 写后整站刷新 + 回执 Toast + 双轨防撞探测。
/// </summary>
public sealed class MainViewModel : ViewModelBase, IWriteHost
{
    private static Brush NeutralDot => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    private static Brush CritDot => ThemeService.ResolveBrush("CritBrush", Brushes.Red);
    private static Brush GoodDot => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    private static Brush AccentDot => ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    private readonly Dictionary<string, object> _pages;
    private readonly Dictionary<string, NavItemViewModel> _navByKey;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _reminderTimer;
    private readonly SemaphoreSlim _reminderGate = new(1, 1);
    private readonly SemaphoreSlim _backupGate = new(1, 1);
    private readonly SemaphoreSlim _settlementGate = new(1, 1);
    private readonly SemaphoreSlim _aiGate = new(1, 1);
    private readonly SemaphoreSlim _aiSurfaceGate = new(1, 1);
    private readonly SemaphoreSlim _syncConfigurationGate = new(1, 1);
    private readonly CancellationTokenSource _aiLifetime = new();
    private readonly AppSettingsService _appSettings = new();
    private IQueryService? _query;
    private IItemWriter? _writer;
    private IReminderService? _reminder;
    private IMaintenanceService? _maintenance;
    private IRecurrenceService? _recurrenceService;
    private IAuditLogStore? _auditLogStore;
    private ISiteWindowsCoreFactory? _coreFactory;
    private IAiClient? _aiClient;
    private readonly List<IAiClient> _retiredAiClients = [];
    private int _activeAiOperations;
    private TaskCompletionSource _aiIdle = CompletedSignal();
    private volatile bool _isAiConfigured;
    private SyncCoordinator? _sync;
    private bool _syncWasRunning;
    private PeerSyncCoordinator? _peerSync;
    private bool _peerSyncWasRunning;
    private DateOnly? _lastBackupDay;
    private DateOnly? _lastSettlementDay;
    private volatile bool _isStopping;
    private Task<ShutdownReport>? _stopDesktopServicesTask;

    public MainViewModel()
    {
        _navByKey = [];
        WorkNav = BuildGroup(null,
            ("workbench", "今日工作台", "IconHome"),
            ("stream", "记录", "IconClock"),
            ("todo", "待办管理", "IconTodo"),
            ("issues", "问题库", "IconIssue"));
        ProjectNav = BuildGroup("工程",
            ("progress", "工程进度", "IconProgress"));
        SystemNav = BuildGroup("系统",
            ("conflicts", "同步冲突", "IconIssue"),
            ("settings", "设置与同步", "IconSettings"));

        Dossier = new DossierViewModel();

        _pages = new Dictionary<string, object>
        {
            ["progress"] = new PlaceholderPageViewModel { Title = "工程进度", MilestoneNote = "后续里程碑交付（节点表 / 关联事项 / 滞后红标）" },
            ["settings"] = new PlaceholderPageViewModel { Title = "设置与同步", MilestoneNote = "正在初始化系统状态" },
        };

        TodayText = TimeText.DayTitle(DateOnly.FromDateTime(TimeText.SiteNow().DateTime));
        SyncDot = NeutralDot;
        SyncStatusText = "同步未接入 · W2 交付";

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        };

        NewItemCommand = new RelayCommand(_ => OpenNewItem());
        SyncNowCommand = new RelayCommand(async _ => await SyncNowAsync());
        CloseDrawerCommand = new RelayCommand(_ => IsDrawerOpen = false);

        _reminderTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _reminderTimer.Tick += async (_, _) => await ScanRemindersAsync();
    }

    private ObservableCollection<NavItemViewModel> BuildGroup(
        string? label, params (string Key, string Title, string IconKey)[] items)
    {
        var group = new ObservableCollection<NavItemViewModel>();
        foreach (var (key, title, iconKey) in items)
        {
            var icon = (Geometry)System.Windows.Application.Current.FindResource(iconKey);
            var item = new NavItemViewModel(key, title, icon, OnNavSelected);
            group.Add(item);
            _navByKey[key] = item;
        }
        return group;
    }

    public ObservableCollection<NavItemViewModel> WorkNav { get; }
    public ObservableCollection<NavItemViewModel> ProjectNav { get; }
    public ObservableCollection<NavItemViewModel> SystemNav { get; }

    public TimeStreamViewModel? Stream { get; private set; }
    public WorkbenchViewModel? Workbench { get; private set; }
    public TodoViewModel? Todo { get; private set; }
    public IssuesViewModel? Issues { get; private set; }
    public ProgressViewModel? Progress { get; private set; }
    public SyncConflictViewModel? SyncConflicts { get; private set; }
    public DossierViewModel Dossier { get; }
    public SettingsViewModel? Settings { get; private set; }

    public event Action? Initialized;
    public event Action<bool>? TrayAttentionChanged;
    public event Action<SyncStatusSnapshot>? DesktopSyncStatusChanged;

    public bool IsInitialized { get; private set; }
    public bool HasTrayAttention { get; private set; }
    public bool ExitOnClose => Settings?.ExitOnClose ?? false;

    private object? _currentPage;
    public object? CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    private string _pageTitle = "";
    public string PageTitle
    {
        get => _pageTitle;
        private set => Set(ref _pageTitle, value);
    }

    public string TodayText { get; }

    private bool _isDrawerOpen;
    public bool IsDrawerOpen
    {
        get => _isDrawerOpen;
        set => Set(ref _isDrawerOpen, value);
    }

    private Brush _syncDot = NeutralDot;
    public Brush SyncDot
    {
        get => _syncDot;
        private set => Set(ref _syncDot, value);
    }

    private string _syncStatusText = "";
    public string SyncStatusText
    {
        get => _syncStatusText;
        private set => Set(ref _syncStatusText, value);
    }

    private string _syncButtonText = "立即同步";
    public string SyncButtonText
    {
        get => _syncButtonText;
        private set => Set(ref _syncButtonText, value);
    }

    private bool _canSyncNow = true;
    public bool CanSyncNow
    {
        get => _canSyncNow;
        private set => Set(ref _canSyncNow, value);
    }

    private string _syncOutageWarning = "";
    public string SyncOutageWarning
    {
        get => _syncOutageWarning;
        private set => Set(ref _syncOutageWarning, value);
    }

    private string _databaseError = "";
    public string DatabaseError
    {
        get => _databaseError;
        private set => Set(ref _databaseError, value);
    }

    /// <summary>F3 双轨防撞：探测到旧版平台（127.0.0.1:8766）运行时顶栏黄条文案。</summary>
    private string _legacyWarning = "";
    public string LegacyWarning
    {
        get => _legacyWarning;
        private set => Set(ref _legacyWarning, value);
    }

    /// <summary>写成功右下角轻提示回执（01 U10 通用底线）。</summary>
    private string _toastText = "";
    public string ToastText
    {
        get => _toastText;
        private set => Set(ref _toastText, value);
    }

    private bool _isToastVisible;
    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => Set(ref _isToastVisible, value);
    }

    public ICommand NewItemCommand { get; }
    public ICommand SyncNowCommand { get; }
    public ICommand CloseDrawerCommand { get; }

    // ══ IWriteHost（F3 唯一写入口门面） ══
    IQueryService IWriteHost.Query => _query
        ?? throw new InvalidOperationException("数据库尚未就绪。");
    IItemWriter IWriteHost.Writer => _writer
        ?? throw new InvalidOperationException("数据库尚未就绪，暂不能写入。");

    bool IWriteHost.IsAiConfigured => _isAiConfigured;
    bool IWriteHost.AreObligationsIgnoredToday =>
        _appSettings.AreObligationsIgnored(DateOnly.FromDateTime(TimeText.SiteNow().DateTime));

    void IWriteHost.ShowToast(string message) => ShowToast(message);

    string IWriteHost.SyncOutageWarning => SyncOutageWarning;

    Task<AiPrefillSuggestion> IWriteHost.PrefillAsync(string text, CancellationToken cancellationToken) =>
        WithAiClientAsync((client, token) => client.PrefillAsync(text, token), cancellationToken);

    Task<AiSniffSuggestion> IWriteHost.SniffAsync(string text, CancellationToken cancellationToken) =>
        WithAiClientAsync((client, token) => client.SniffAsync(text, token), cancellationToken);

    Task<AiReviewSuggestion> IWriteHost.ReviewAsync(string summary, CancellationToken cancellationToken) =>
        WithAiClientAsync((client, token) => client.ReviewAsync(summary, token), cancellationToken);

    Task<IReadOnlyList<AiRecurrenceSuggestion>> IWriteHost.SuggestRecurrenceAsync(
        IReadOnlyList<RecentTaskSummary> recentTasks,
        CancellationToken cancellationToken) =>
        WithAiClientAsync((client, token) => client.SuggestRecurrenceAsync(recentTasks, token), cancellationToken);

    Task<IReadOnlyList<ObligationSuggestion>> IWriteHost.ScanObligationsAsync(
        IReadOnlyList<DailyTextInput> texts,
        CancellationToken cancellationToken) =>
        WithAiClientAsync((client, token) => client.ScanObligationsAsync(texts, token), cancellationToken);

    void IWriteHost.OpenNewItem(NewItemPrefill? prefill) => OpenNewItem(prefill);
    void IWriteHost.IgnoreObligationsToday() =>
        _appSettings.IgnoreObligations(DateOnly.FromDateTime(TimeText.SiteNow().DateTime));

    public void OpenNewItem(NewItemPrefill? prefill = null)
    {
        if (_writer is null)
        {
            AppInteraction.Current.Alert("新建事项", "数据库尚未就绪，暂不能录入。");
            return;
        }
        AppInteraction.Current.ShowNewItem(this, prefill?.ItemType, prefill);
    }

    public void ShowToast(string message)
    {
        ToastText = message;
        IsToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private async Task<T> WithAiClientAsync<T>(
        Func<IAiClient, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (_isStopping) throw new OperationCanceledException("应用正在退出。", cancellationToken);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _aiLifetime.Token);
        var effectiveToken = linkedCancellation.Token;
        IAiClient client;
        await _aiGate.WaitAsync(effectiveToken);
        try
        {
            if (_isStopping) throw new OperationCanceledException("应用正在退出。", effectiveToken);
            if (_aiClient is null) ReloadAiClientCore();
            client = _aiClient!;
            if (_activeAiOperations++ == 0)
                _aiIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        finally
        {
            _aiGate.Release();
        }
        try
        {
            return await action(client, effectiveToken);
        }
        finally
        {
            await _aiGate.WaitAsync(CancellationToken.None);
            try
            {
                if (--_activeAiOperations == 0) _aiIdle.TrySetResult();
            }
            finally
            {
                _aiGate.Release();
            }
        }
    }

    private void ReloadAiClientCore()
    {
        var replacement = new SiteWindowsCoreFactory().CreateAiClientFromConfig(AppEnvironment.SyncConfigPath);
        var previous = _aiClient;
        _aiClient = replacement;
        _isAiConfigured = replacement.IsConfigured;
        if (previous is not null) _retiredAiClients.Add(previous);
    }

    public async Task ReloadAiClientAsync(CancellationToken cancellationToken = default)
    {
        var refreshSurfaces = false;
        await _aiGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping) throw new OperationCanceledException("应用正在退出。", cancellationToken);
            ReloadAiClientCore();
            refreshSurfaces = true;
        }
        finally
        {
            _aiGate.Release();
        }
        if (refreshSurfaces)
            _ = RefreshAiSurfacesAsync(
                CancellationToken.None,
                waitForTurn: true);
    }

    public async Task<bool> TestAiAsync(CancellationToken cancellationToken = default) =>
        await WithAiClientAsync((client, token) => client.TestAsync(token), cancellationToken);

    public void ReportDesktopActionRejected(string message)
    {
        DatabaseError = message;
        ShowToast(message);
    }

    /// <summary>写后整站刷新：计数角标 + 各页数据 + 打开的卷宗。</summary>
    public async Task RefreshAllAsync() => await RefreshCoreAsync();

    /// <summary>O2：脏页机制 —— 事项写只把受影响的页打脏，刷新只查这些切片。</summary>
    private readonly HashSet<string> _dirtyPages = new(StringComparer.Ordinal);

    private readonly HashSet<string> _dirtyDossierIds = new(StringComparer.Ordinal);

    private readonly HashSet<string> _lastReportedReminderSkips = new(StringComparer.Ordinal);

    public async Task RefreshAfterItemWriteAsync(SiteItem written)
    {
        MarkItemWriteDirty(written);
        await FlushDirtyPagesAsync();
    }

    public async Task RefreshAfterItemWritesAsync(IReadOnlyList<SiteItem> written)
    {
        foreach (var item in written) MarkItemWriteDirty(item);
        await FlushDirtyPagesAsync();
    }

    private void MarkItemWriteDirty(SiteItem written)
    {
        _dirtyPages.Add("counts");
        _dirtyPages.Add("workbench");
        _dirtyPages.Add("stream");
        if (written.ItemType == "issue") _dirtyPages.Add("issues");
        _dirtyDossierIds.Add(written.Id);
    }

    private async Task FlushDirtyPagesAsync()
    {
        if (_query is null) return;
        try
        {
            if (_dirtyPages.Remove("counts")) await LoadCountsAsync(CancellationToken.None);
            if (_dirtyPages.Remove("workbench") && Workbench is not null)
                await Workbench.LoadAsync(CancellationToken.None, includeSuggestions: false);
            if (_dirtyPages.Remove("stream") && Stream is not null)
                await Stream.LoadAsync(CancellationToken.None);
            if (_dirtyPages.Remove("issues") && Issues is not null)
                await Issues.LoadAsync(CancellationToken.None, includeAiReview: false);
            _dirtyPages.Clear();

            if (IsDrawerOpen && Dossier.Item is { } open && _dirtyDossierIds.Contains(open.Id))
                await Dossier.ReloadAsync(_query);
            _dirtyDossierIds.Clear();
        }
        catch (Exception ex)
        {
            DatabaseError = $"写后刷新失败：{ex.Message}";
        }
    }

    private async Task RefreshCoreAsync()
    {
        if (_query is null) return;
        try
        {
            await LoadCountsAsync(CancellationToken.None);
            if (Workbench is not null) await Workbench.LoadAsync(CancellationToken.None, includeSuggestions: false);
            if (Stream is not null) await Stream.LoadAsync(CancellationToken.None);
            if (Todo is not null) await Todo.LoadAsync(CancellationToken.None);
            if (Issues is not null) await Issues.LoadAsync(CancellationToken.None, includeAiReview: false);
            if (Progress is not null) await Progress.LoadAsync(CancellationToken.None);
            if (IsDrawerOpen && Dossier.HasItem) await Dossier.ReloadAsync(_query);
            _ = RefreshAiSurfacesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            DatabaseError = $"写后刷新失败：{ex.Message}";
        }
    }

    private void OnNavSelected(NavItemViewModel item) => ShowPage(item.Key);

    public void SelectPage(string key)
    {
        if (_navByKey.TryGetValue(key, out var nav)) nav.Select();
    }

    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        foreach (var nav in WorkNav.Concat(ProjectNav).Concat(SystemNav))
        {
            nav.IsSelected = nav.Key == key;
        }
        CurrentPage = page;
        PageTitle = page switch
        {
            PlaceholderPageViewModel p => p.Title,
            WorkbenchViewModel => "今日工作台",
            TimeStreamViewModel => "记录",
            TodoViewModel => "待办管理",
            IssuesViewModel => "问题库",
            ProgressViewModel => "工程进度",
            SyncConflictViewModel => "同步冲突",
            SettingsViewModel => "设置与同步",
            _ => "",
        };
        if (page is SettingsViewModel settings) settings.RefreshRegistryState();
        if (page is SyncConflictViewModel conflicts && !conflicts.HasLoaded)
        {
            _ = conflicts.LoadAsync();
        }

        IsDrawerOpen = false;
    }

    /// <summary>打开卷宗抽屉（时间流卡片与当日面板条目共用，只读）。</summary>
    public void OpenDossier(ItemCardViewModel card)
    {
        IsDrawerOpen = true;
        if (_query is not null) _ = LoadDossierSafelyAsync(_query, card);
    }

    private async Task LoadDossierSafelyAsync(IQueryService query, ItemCardViewModel card)
    {
        try
        {
            await Dossier.LoadAsync(query, card);
        }
        catch (Exception exception)
        {
            ShowToast($"卷宗打开失败：{exception.Message}");
        }
    }

    /// <summary>托盘、Toast 与重复启动入口共用：激活主窗并直达指定事项卷宗。</summary>
    public async Task OpenItemAsync(string itemId)
    {
        if (_query is null || string.IsNullOrWhiteSpace(itemId)) return;
        var item = (await _query.GetAllAsync()).FirstOrDefault(candidate => candidate.Id == itemId);
        if (item is null)
        {
            ShowToast("事项已不存在或已被同步移除");
            return;
        }
        var card = new ItemCardViewModel(item);
        SelectPage(card.IsIssue ? "issues" : "todo");
        OpenDossier(card);
    }

    /// <summary>CR-009 正常闭环预检：列表尚有未勾项目时，卷宗展示完整清单与 Core 同款拒绝文案。</summary>
    public async Task OpenDossierWithChecklistGuardAsync(ItemCardViewModel card, int incompleteCount)
    {
        IsDrawerOpen = true;
        if (_query is null) return;
        await Dossier.LoadAsync(_query, card);
        Dossier.ShowUnfinishedStepsError(incompleteCount);
    }

    /// <summary>启动：迁移/查询 → W3-B 提醒、备份、同步调度 → 页面与托盘状态。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(AppEnvironment.DatabasePath))
        {
            DatabaseError = $"未找到数据库：{AppEnvironment.DatabasePath}（可用 --db 或 SITE_WINDOWS_DB 指定）";
            SyncDot = CritDot;
            SyncStatusText = "库未找到";
            SelectPage(AppEnvironment.InitialPage ?? "workbench");
            CompleteInitialization();
            return;
        }

        try
        {
            var factory = new SiteWindowsCoreFactory();
            _coreFactory = factory;
            await factory.CreateMigrator(AppEnvironment.DatabasePath).MigrateAsync(cancellationToken);
            _query = factory.OpenReadOnly(AppEnvironment.DatabasePath);
            _writer = factory.OpenWriter(AppEnvironment.DatabasePath);
            _reminder = factory.OpenReminderService(AppEnvironment.DatabasePath);
            _maintenance = factory.OpenMaintenanceService(AppEnvironment.DatabasePath);
            _recurrenceService = factory.OpenRecurrenceService(AppEnvironment.DatabasePath);
            _auditLogStore = factory.OpenAuditLogStore(AppEnvironment.DatabasePath);
            try
            {
                await ReloadAiClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping)
            {
                throw;
            }
            catch
            {
                // AI 配置损坏不能阻断本地数据库与桌面常驻能力；
                // 用一个保证不存在的配置路径取得 Core 的未配置客户端，让各页展示降级文案。
                await _aiGate.WaitAsync(cancellationToken);
                try
                {
                    if (!_isStopping && _aiClient is null)
                    {
                        var disabledConfig = Path.Combine(
                            Path.GetTempPath(),
                            "SiteWindows.App",
                            $".ai-disabled-{Guid.NewGuid():N}.json");
                        _aiClient = factory.CreateAiClientFromConfig(disabledConfig);
                        _isAiConfigured = false;
                    }
                }
                finally
                {
                    _aiGate.Release();
                }
            }
            Dossier.Host = this;

            Stream = new TimeStreamViewModel(this, OpenDossier);
            Workbench = new WorkbenchViewModel(this, OpenDossier);
            Todo = new TodoViewModel(this, OpenDossier);
            Issues = new IssuesViewModel(this, OpenDossier);
            Progress = new ProgressViewModel(
                _query,
                factory.OpenProgressNodeWriter(AppEnvironment.DatabasePath),
                factory.OpenProgressImportService(AppEnvironment.DatabasePath),
                new ProgressPageInteraction(),
                OpenDossier,
                () => _appSettings.MultiEndpointEnabled,
                () => _appSettings.PeerRole);
            SyncConflicts = new SyncConflictViewModel(
                factory.OpenSyncConflictService(AppEnvironment.DatabasePath),
                message => AppInteraction.Current.Confirm(message, "同步冲突"));
            _pages["stream"] = Stream;
            _pages["workbench"] = Workbench;
            _pages["todo"] = Todo;
            _pages["issues"] = Issues;
            _pages["progress"] = Progress;
            _pages["conflicts"] = SyncConflicts;
            var peerDeviceService = factory.OpenPeerDeviceService(AppEnvironment.DatabasePath);
            _peerSync = new PeerSyncCoordinator(
                factory.OpenPeerC2CService(AppEnvironment.DatabasePath, AppEnvironment.SyncConfigPath),
                peerDeviceService,
                () => _appSettings.MultiEndpointEnabled,
                () => _appSettings.PeerRole,
                TimeSpan.FromMinutes(2));
            _peerSync.StatusChanged += OnPeerSyncStatusChanged;
            Settings = new SettingsViewModel(
                this,
                _appSettings,
                _recurrenceService,
                _auditLogStore!,
                peerDeviceService,
                _peerSync);
            _pages["settings"] = Settings;
            Raise(nameof(Stream));
            Raise(nameof(Workbench));
            Raise(nameof(Todo));
            Raise(nameof(Issues));
            Raise(nameof(Progress));
            Raise(nameof(SyncConflicts));
            Raise(nameof(Settings));

            await LoadCountsAsync(cancellationToken);
            await Stream.LoadAsync(cancellationToken);
            await Workbench.LoadAsync(cancellationToken, includeSuggestions: false);
            await Todo.LoadAsync(cancellationToken);
            await Issues.LoadAsync(cancellationToken, includeAiReview: false);
            await Progress.LoadAsync(cancellationToken);

            await ReconcileBackupsOnceAsync(cancellationToken);
            await EnsureDailyOperationsAsync(cancellationToken);
            if (!_isStopping)
            {
                if (PeerSyncCoordinator.ShouldRunPhoneSync(
                        _appSettings.MultiEndpointEnabled,
                        _appSettings.PeerRole))
                {
                    ConfigureSync(factory);
                }
                else
                {
                    ApplySyncUnavailable("从机角色只运行电脑间同步；手机 03 通道由主机独占。");
                }
                _peerSync.Start();
                _reminderTimer.Start();
                if (AppEnvironment.DemoToastKind is null)
                    await ScanRemindersAsync();
            }

            // 验收钩子必须放在启动扫描之后，模拟的是“应用已跨过午夜”的稳定状态；
            // 否则启动提醒扫描会立刻消耗这次跨日门禁，无法验证后续首次操作。
            if (!_isStopping && AppEnvironment.SimulateCrossDayOperation)
            {
                var yesterday = DateOnly.FromDateTime(TimeText.SiteNow().DateTime).AddDays(-1);
                _lastBackupDay = yesterday;
                _lastSettlementDay = yesterday;
                DatabaseError = "验收副本：已模拟跨日，下一次窗口操作将先备份并结算周期规则。";
            }

            // 验收辅助：--search 预设时间流搜索词
            if (AppEnvironment.InitialSearch is { } search) Stream.SearchText = search;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping)
        {
            // 窗口退出期间的初始化取消不伪装成数据库故障。
        }
        catch (SyncConfigurationException ex)
        {
            // CR-023B：配置文件的问题不冒充数据库故障。库是好的，同步不可用而已。
            DatabaseError = $"同步配置有问题：{ex.Message}";
            SyncDot = CritDot;
            SyncStatusText = "同步配置有问题";
        }
        catch (Exception ex)
        {
            DatabaseError = $"数据库打开失败：{ex.Message}";
            SyncDot = CritDot;
            SyncStatusText = "库打开失败";
        }

        if (_isStopping) return;
        SelectPage(AppEnvironment.InitialPage ?? "workbench");

        // F3 双轨防撞：旧版 Python 平台（默认 127.0.0.1:8766）在跑则顶栏黄条
        _ = ProbeLegacyPlatformAsync();

        // 验收辅助：--open-first 在页面选定后自动打开首条卷宗
        if (AppEnvironment.OpenFirstCard &&
            Stream?.Sections.FirstOrDefault()?.Items.FirstOrDefault() is { } first)
            OpenDossier(first);

        // 验收辅助（F3 截图）：--dialog 自动打开指定写弹窗
        if (AppEnvironment.InitialDialog is { } dialog) _ = OpenDialogForCaptureAsync(dialog);

        if (AppEnvironment.DemoObligation && Workbench is not null)
            _ = Workbench.LoadObligationSuggestionsAsync(CancellationToken.None);

        if (AppEnvironment.DemoToastKind is { } toastKind) _ = ShowDemoToastAsync(toastKind);
        CompleteInitialization();
    }

    private void CompleteInitialization()
    {
        if (IsInitialized) return;
        IsInitialized = true;
        Initialized?.Invoke();
        _ = RefreshAiSurfacesAsync(CancellationToken.None);
    }

    private async Task RefreshAiSurfacesAsync(
        CancellationToken cancellationToken,
        bool waitForTurn = false)
    {
        if (_isStopping) return;
        if (waitForTurn)
            await _aiSurfaceGate.WaitAsync(cancellationToken);
        else if (!_aiSurfaceGate.Wait(0))
            return;
        try
        {
            if (_isStopping) return;
            var tasks = new List<Task>();
            if (Workbench is not null) tasks.Add(Workbench.LoadPrefillSuggestionsAsync(cancellationToken));
            if (Issues is not null) tasks.Add(Issues.RefreshAiReviewAsync(cancellationToken));
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping)
        {
            // 退出时取消后台建议，不影响本地页面和写路径。
        }
        catch
        {
            // 各页面自行保留规则建议/降级文案；后台 AI 失败不能反向阻断主界面。
        }
        finally
        {
            _aiSurfaceGate.Release();
        }
    }

    private void ConfigureSync(ISiteWindowsCoreFactory factory)
    {
        if (AppEnvironment.SimulateStaleSync)
        {
            var simulatedAt = TimeText.SiteNow().AddDays(-2).AddHours(-3);
            var simulated = new SyncStatusSnapshot(
                false,
                "同步已断流",
                SyncAttemptOutcome.Failed,
                simulatedAt,
                simulatedAt,
                simulatedAt,
                12,
                4,
                "最近一次连接失败：验收副本模拟断流。",
                "08-06 09:20 同步轮次失败。");
            ApplySyncSnapshot(simulated);
            return;
        }

        if (string.IsNullOrWhiteSpace(AppEnvironment.SyncConfigPath) ||
            !File.Exists(AppEnvironment.SyncConfigPath))
        {
            ApplySyncUnavailable($"未找到配置：{AppEnvironment.SyncConfigPath}");
            return;
        }

        try
        {
            var inner = factory.CreateSyncServiceFromConfig(
                AppEnvironment.DatabasePath,
                AppEnvironment.SyncConfigPath);
            _sync = new SyncCoordinator(factory, inner, _appSettings, _ => EnsureDailyBackupAsync());
            _sync.StatusChanged += OnSyncStatusChanged;
            ApplySyncSnapshot(_sync.Snapshot);
            _sync.Start();
        }
        catch (Exception ex)
        {
            ApplySyncUnavailable(ex.Message);
        }
    }

    private void ApplySyncUnavailable(string reason)
    {
        var stored = _appSettings.LoadSyncState();
        var hasHistory = stored.LastSuccessAt is not null ||
                         stored.LastAttemptAt is not null ||
                         stored.FailureSinceAt is not null;
        var snapshot = new SyncStatusSnapshot(
            false,
            "同步未配置",
            hasHistory ? SyncAttemptOutcome.Failed : SyncAttemptOutcome.None,
            stored.LastSuccessAt,
            stored.LastAttemptAt,
            stored.FailureSinceAt,
            stored.InboundCount,
            stored.OutboundCount,
            reason,
            "");
        ApplySyncSnapshot(snapshot);
        Settings?.ApplySyncUnavailable(reason);
    }

    private void OnSyncStatusChanged(SyncStatusSnapshot snapshot)
    {
        System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var completedThisRun = _syncWasRunning && !snapshot.IsSyncing &&
                                   snapshot.LastOutcome is SyncAttemptOutcome.Success or SyncAttemptOutcome.Partial;
            _syncWasRunning = snapshot.IsSyncing;
            ApplySyncSnapshot(snapshot);
            if (completedThisRun)
                _ = RefreshAfterSyncAsync();
        });
    }

    private async Task RefreshAfterSyncAsync()
    {
        await RefreshCoreAsync();
        if (Workbench is not null)
            await Workbench.LoadObligationSuggestionsAsync(CancellationToken.None);
    }

    public async Task ApplyPeerConfigurationChangedAsync()
    {
        Progress?.RefreshImportPermission();
        if (_peerSync is null || _isStopping) return;
        var enabled = _appSettings.MultiEndpointEnabled;
        var role = _appSettings.PeerRole;

        // Turning the feature off must cancel C2C first. Entering secondary mode must stop the
        // phone scheduler before waking C2C, so a secondary never performs a 03 file operation.
        if (!enabled) _peerSync.NotifyConfigurationChanged();

        // D7：无界 WaitAsync 替换为有限等待；超时不持有 gate，绝不 Release。
        var waiter = new SyncConfigurationGateWaiter(
            _syncConfigurationGate,
            TimeSpan.FromSeconds(2),
            message => DiagnosticLog.Default.Write("sync", message));
        if (!await waiter.TryAcquireAsync())
        {
            return;
        }

        try
        {
            if (_isStopping) return;
            if (PeerSyncCoordinator.ShouldRunPhoneSync(enabled, role))
            {
                if (_sync is null && _coreFactory is not null) ConfigureSync(_coreFactory);
            }
            else
            {
                await StopPhoneSyncAsync();
                ApplySyncUnavailable("从机角色只运行电脑间同步；手机 03 通道由主机独占。");
            }
        }
        finally
        {
            _syncConfigurationGate.Release();
        }

        if (enabled) _peerSync.NotifyConfigurationChanged();
    }

    private async Task StopPhoneSyncAsync()
    {
        if (_sync is null) return;
        _sync.StatusChanged -= OnSyncStatusChanged;
        await _sync.DisposeAsync();
        _sync = null;
        _syncWasRunning = false;
    }

    private void OnPeerSyncStatusChanged(PeerSyncSnapshot snapshot)
    {
        System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var completedWithChanges = _peerSyncWasRunning
                                       && !snapshot.IsRunning
                                       && snapshot.AppliedCount > 0
                                       && string.IsNullOrWhiteSpace(snapshot.Error);
            _peerSyncWasRunning = snapshot.IsRunning;
            Settings?.ApplyPeerSyncStatus(snapshot);
            if (completedWithChanges) _ = RefreshAfterPeerMergeAsync();
        });
    }

    private async Task RefreshAfterPeerMergeAsync()
    {
        await RefreshCoreAsync();
        ShowToast("多端数据已合并");
    }

    private void ApplySyncSnapshot(SyncStatusSnapshot snapshot)
    {
        Settings?.ApplySyncStatus(snapshot);
        CanSyncNow = !snapshot.IsSyncing;
        SyncButtonText = snapshot.IsSyncing ? "同步中…" : "立即同步";
        SyncStatusText = snapshot.StateText;
        SyncDot = snapshot.IsSyncing
            ? AccentDot
            : snapshot.LastOutcome is SyncAttemptOutcome.Partial or SyncAttemptOutcome.Failed
                ? CritDot
                : snapshot.LastOutcome == SyncAttemptOutcome.Success ? GoodDot : NeutralDot;

        var reference = snapshot.LastSuccessAt ?? snapshot.FailureSinceAt;
        var age = reference is null ? TimeSpan.Zero : TimeText.SiteNow() - reference.Value;
        SyncOutageWarning = reference is not null && age > TimeSpan.FromDays(1)
            ? $"同步已断流 {(int)age.TotalDays} 天，数据可能不是最新。请检查网络后立即同步。"
            : "";
        DesktopSyncStatusChanged?.Invoke(snapshot);
    }

    public async Task SyncNowAsync() => await SyncNowWithOutcomeAsync();

    public async Task<SyncAttemptOutcome> SyncNowWithOutcomeAsync()
    {
        await EnsureDailyBackupAsync();
        if (_isStopping) return SyncAttemptOutcome.None;
        if (_sync is null)
        {
            ShowToast("同步未配置，请到设置与同步页检查配置");
            return SyncAttemptOutcome.None;
        }

        try
        {
            await _sync.SyncNowAsync();
            var outcome = _sync.Snapshot.LastOutcome;
            ShowToast(outcome == SyncAttemptOutcome.Success
                ? "同步完成"
                : "同步完成，含失败项，详情见设置与同步页");
            return outcome;
        }
        catch (OperationCanceledException)
        {
            // 退出过程中取消，不显示误导性失败。
            return SyncAttemptOutcome.None;
        }
        catch
        {
            ShowToast("同步失败，详情见设置与同步页");
            return SyncAttemptOutcome.Failed;
        }
    }

    public Task<ShutdownReport> StopDesktopServicesAsync(CancellationToken cancellationToken = default) =>
        _stopDesktopServicesTask ??= StopDesktopServicesCoreAsync(cancellationToken);

    private Task<ShutdownReport> StopDesktopServicesCoreAsync(CancellationToken cancellationToken)
    {
        // 前置动作必须同步先做，且不进步骤表：它们瞬时完成，且要先挡住新的后台写入。
        _isStopping = true;
        _aiLifetime.Cancel();
        _reminderTimer.Stop();

        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromSeconds(2),
            totalBudget: TimeSpan.FromSeconds(5));
        return sequencer.RunAsync(BuildShutdownSteps(), cancellationToken);
    }

    /// <summary>
    /// CR-022：原先九处无超时无 token 的 await 拆成七个具名步骤。
    /// gate 的获取/释放配对与原顺序**逐字保持不变**；变的只是「等多久」。
    /// 注意：gate 获取超时时会抛 OperationCanceledException，此时并未持有 gate，
    /// 因此不能释放——这也是每个 gate 步骤都把 Release 放在获取成功之后的原因。
    /// </summary>
    private IReadOnlyList<ShutdownStep> BuildShutdownSteps() =>
    [
        new ShutdownStep("提醒扫描收尾", async ct =>
        {
            await _reminderGate.WaitAsync(ct);
            _reminderGate.Release();
        }),
        new ShutdownStep("每日备份收尾", async ct =>
        {
            await _backupGate.WaitAsync(ct);
            _backupGate.Release();
        }),
        new ShutdownStep("结算写入收尾", async ct =>
        {
            await _settlementGate.WaitAsync(ct);
            _settlementGate.Release();
        }),
        new ShutdownStep("手机同步停止", async ct =>
        {
            await _syncConfigurationGate.WaitAsync(ct);
            try
            {
                await StopPhoneSyncAsync();
            }
            finally
            {
                _syncConfigurationGate.Release();
            }
        }),
        new ShutdownStep("电脑间同步停止", async _ =>
        {
            if (_peerSync is null) return;
            _peerSync.StatusChanged -= OnPeerSyncStatusChanged;
            await _peerSync.DisposeAsync();
            _peerSync = null;
        }),
        new ShutdownStep("AI 请求收尾", async ct =>
        {
            await _aiGate.WaitAsync(ct);
            Task aiIdle;
            try
            {
                aiIdle = _aiIdle.Task;
            }
            finally
            {
                _aiGate.Release();
            }

            await aiIdle.WaitAsync(ct);
        }),
        new ShutdownStep("AI 客户端释放", async ct =>
        {
            await _aiGate.WaitAsync(ct);
            try
            {
                _aiClient?.Dispose();
                foreach (var retired in _retiredAiClients) retired.Dispose();
                _retiredAiClients.Clear();
                _aiClient = null;
                _isAiConfigured = false;
            }
            finally
            {
                _aiGate.Release();
            }
        }),
    ];

    private async Task ScanRemindersAsync()
    {
        if (_isStopping || _reminder is null || !await _reminderGate.WaitAsync(0)) return;
        try
        {
            if (_isStopping) return;

            // CR-023：备份自己失败就自己报，不再冒充「提醒扫描失败」，也不再拖垮整轮扫描。
            try
            {
                await EnsureDailyBackupAsync();
            }
            catch (Exception exception)
            {
                DiagnosticLog.Default.Write("backup", $"每日备份失败：{exception.Message}");
                DatabaseError = $"每日备份失败：{exception.Message}";
            }

            if (_isStopping) return;

            ReminderScanResult scanResult;
            try
            {
                scanResult = await _reminder.ScanAsync(TimeText.SiteNow());
            }
            catch (Exception exception)
            {
                DiagnosticLog.Default.Write("reminder", $"扫描查询失败：{exception.Message}");
                DatabaseError = $"提醒扫描失败：{exception.Message}";
                return;
            }

            // §8.2：坏时间戳只跳过该条；把逐条安全报告写诊断日志并交给设置页摘要。
            // L-11：脏行诊断按 (item, kind) 去重 —— 同一组脏行不每个 tick 重记；
            // 干净扫描复位诊断，脏行修好后旧文案不再残留。
            var skipKeys = scanResult.Skipped
                .Select(skip => $"{skip.ItemId}\u001f{skip.Kind}")
                .ToHashSet(StringComparer.Ordinal);
            if (skipKeys.Count == 0)
            {
                if (_lastReportedReminderSkips.Count > 0)
                {
                    _lastReportedReminderSkips.Clear();
                    Settings?.ClearReminderDiagnostics();
                }
            }
            else if (!skipKeys.SetEquals(_lastReportedReminderSkips))
            {
                var summary = $"提醒扫描跳过 {scanResult.Skipped.Count} 条无法解析的提醒时间："
                    + string.Join("；", scanResult.Skipped.Select(skip => $"{skip.ItemId} {skip.Kind}"));
                DiagnosticLog.Default.Write("reminder", summary);
                Settings?.ApplyReminderDiagnostics(summary);
                _lastReportedReminderSkips.Clear();
                _lastReportedReminderSkips.UnionWith(skipKeys);
            }

            // CR-023：逐条派发，一条失败不影响其余（D5）。
            var dispatcher = new ReminderDispatcher(
                WindowsNotificationService.Show,
                (candidate, token) => _reminder.MarkFiredAsync(candidate.ItemId, candidate.Kind, candidate.At, token));
            var report = await dispatcher.DispatchAsync(scanResult.Candidates);

            if (report.HasFailures)
            {
                DiagnosticLog.Default.Write("reminder", report.Summary);
                DatabaseError = $"部分提醒未能发出：{report.Summary}";
            }

            await RefreshTrayAttentionAsync();
        }
        catch (Exception ex)
        {
            // 兜底仍保留：托盘刷新等意外仍要有人接。
            DiagnosticLog.Default.Write("reminder", $"提醒扫描异常：{ex.Message}");
            DatabaseError = $"提醒扫描失败：{ex.Message}";
        }
        finally
        {
            _reminderGate.Release();
        }
    }

    public async Task PostponeFromToastAsync(string itemId, string delayKind)
    {
        if (_writer is null) return;
        try
        {
            await EnsureDailyBackupAsync();
            if (_isStopping) return;
            var delay = ReminderSchedule.Resolve(delayKind, TimeText.SiteNow());
            await _writer.PatchAsync(itemId, new ItemPatch(new Dictionary<string, object?>
            {
                ["remind_at"] = TimeText.ToIso(delay.At),
            }));
            ShowToast($"已推迟到 {delay.Label}");
            await RefreshAllAsync();
        }
        catch (Exception ex)
        {
            DatabaseError = ex.Message;
            App.Current.ShowMainWindow();
        }
    }

    public async Task CompleteFromToastAsync(string itemId)
    {
        await EnsureDailyBackupAsync();
        if (_isStopping) return;
        var card = await FindCardAsync(itemId);
        if (card is null) return;
        AppInteraction.Current.ShowCloseItem(this, card, CloseMode.Normal);
    }

    public async Task<IReadOnlyList<MiniPanelEntry>> GetMiniPanelEntriesAsync()
    {
        if (_query is null) return [];
        var now = TimeText.SiteNow();
        var today = DateOnly.FromDateTime(now.DateTime);
        var entries = new List<(int Rank, DateTimeOffset At, MiniPanelEntry Entry)>();
        foreach (var item in await _query.GetAllAsync())
        {
            if (item.ItemType is not ("issue" or "task") ||
                item.Status == "已闭环" ||
                !string.IsNullOrEmpty(item.ClosedAt)) continue;

            var due = TimeText.Parse(item.DueAt);
            var remind = TimeText.Parse(item.RemindAt);
            var summary = FirstLine(item.Text);
            if (due is { } dueAt && DateOnly.FromDateTime(dueAt.DateTime) < today)
            {
                entries.Add((0, dueAt, new MiniPanelEntry(
                    item.Id, "已逾期", summary, TimeText.MonthDay(item.DueAt), true)));
            }
            else if (remind is { } remindAt && remindAt <= now)
            {
                entries.Add((1, remindAt, new MiniPanelEntry(
                    item.Id, "该开始准备", summary, TimeText.HourMinute(item.RemindAt), false)));
            }
            else if (due is { } todayDue && DateOnly.FromDateTime(todayDue.DateTime) == today)
            {
                entries.Add((2, todayDue, new MiniPanelEntry(
                    item.Id, "今天到期", summary, TimeText.HourMinute(item.DueAt), false)));
            }
        }

        return entries.OrderBy(entry => entry.Rank)
            .ThenBy(entry => entry.At)
            .Take(5)
            .Select(entry => entry.Entry)
            .ToList();
    }

    private async Task<ItemCardViewModel?> FindCardAsync(string itemId)
    {
        if (_query is null) return null;
        var item = (await _query.GetAllAsync()).FirstOrDefault(candidate => candidate.Id == itemId);
        return item is null ? null : new ItemCardViewModel(item);
    }

    private async Task ShowDemoToastAsync(string kind)
    {
        var card = _query is null
            ? null
            : (await _query.GetAllAsync())
                .FirstOrDefault(item =>
                    item.ItemType is "issue" or "task" &&
                    item.Status != "已闭环" &&
                    (string.IsNullOrWhiteSpace(AppEnvironment.DemoItemId) || item.Id == AppEnvironment.DemoItemId));
        if (card is null) return;
        WindowsNotificationService.ClearHistoryForDemo();
        var reminderKind = kind.Equals("due", StringComparison.OrdinalIgnoreCase)
            ? ReminderKind.Due
            : ReminderKind.Remind;
        WindowsNotificationService.Show(new ReminderCandidate(
            card.Id,
            reminderKind,
            TimeText.ToIso(TimeText.SiteNow()),
            reminderKind == ReminderKind.Due ? "今天到期" : "该开始准备",
            FirstLine(card.Text)));
    }

    private async Task ReconcileBackupsOnceAsync(CancellationToken cancellationToken)
    {
        if (_isStopping || _maintenance is null) return;
        try
        {
            var result = await _maintenance.ReconcileBackupsAsync(cancellationToken);
            if (result.Backfilled > 0 || result.Cleaned > 0)
            {
                DiagnosticLog.Default.Write(
                    "backup-reconcile",
                    $"补记完成：backfilled={result.Backfilled} cleaned={result.Cleaned}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("backup-reconcile", $"补记异常：{ex.Message}");
        }
    }

    /// <summary>
    /// W3/W4 共用的跨日门禁：当天首个入口先检查备份，再结算周期规则。
    /// 保留旧方法名供同步调度和窗口事件调用，语义已扩展为全部每日操作。
    /// </summary>
    public Task EnsureDailyBackupAsync() => EnsureDailyOperationsAsync(CancellationToken.None);

    private async Task EnsureDailyOperationsAsync(CancellationToken cancellationToken)
    {
        if (_isStopping) return;
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        if (_lastBackupDay != today)
            await RunBackupAsync(cancellationToken, force: false);
        if (_lastSettlementDay != today)
            await RunSettlementAsync(cancellationToken);
    }

    public async Task BackupNowAsync() => await RunBackupAsync(CancellationToken.None, force: true);

    private async Task RunBackupAsync(CancellationToken cancellationToken, bool force)
    {
        if (_isStopping || _maintenance is null) return;
        await _backupGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping) return;
            var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
            if (!force && _lastBackupDay == today) return;

            var result = await _maintenance.BackupAsync(cancellationToken);
            _lastBackupDay = DateOnly.FromDateTime(result.BackupAt.DateTime);
            Settings?.ApplyBackupResult(result);
        }
        catch (Exception ex)
        {
            Settings?.ApplyBackupFailure(ex.Message);
        }
        finally
        {
            _backupGate.Release();
        }
    }

    private async Task RunSettlementAsync(CancellationToken cancellationToken)
    {
        if (_isStopping || _recurrenceService is null) return;
        await _settlementGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping) return;
            var now = TimeText.SiteNow();
            var today = DateOnly.FromDateTime(now.DateTime);
            if (_lastSettlementDay == today) return;

            var result = await _recurrenceService.SettleAsync(now, cancellationToken);
            _lastSettlementDay = today;
            foreach (var item in result.GeneratedItems)
                ShowToast($"已生成周期任务：{FirstLine(item.Text)}");
            if (result.GeneratedCount > 0)
                await RefreshCoreAsync();
        }
        catch (Exception ex)
        {
            DatabaseError = $"周期结算失败：{ex.Message}";
        }
        finally
        {
            _settlementGate.Release();
        }
    }

    private async Task RefreshTrayAttentionAsync()
    {
        if (_query is null) return;
        var now = TimeText.SiteNow();
        var today = DateOnly.FromDateTime(now.DateTime);
        var items = await _query.GetAllAsync();
        var attention = items.Any(item =>
            item.ItemType is "issue" or "task" &&
            item.Status != "已闭环" &&
            string.IsNullOrEmpty(item.ClosedAt) &&
            ((TimeText.DayOf(item.DueAt) is { } due && due <= today) ||
             (TimeText.Parse(item.RemindAt) is { } remind && remind <= now)));
        if (attention == HasTrayAttention) return;
        HasTrayAttention = attention;
        TrayAttentionChanged?.Invoke(attention);
    }

    private static string FirstLine(string text) => TextUtil.FirstLine(text);

    /// <summary>F3 双轨防撞探测：8766 被占用即视为旧版平台在跑（只探测不写入）。</summary>
    private async Task ProbeLegacyPlatformAsync()
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync("127.0.0.1", 8766);
            var finished = await Task.WhenAny(connect, Task.Delay(600));
            if (finished == connect && client.Connected)
                LegacyWarning = "检测到旧版平台正在运行，请勿两边同时写入";
        }
        catch
        {
            // 探测失败一律视为未运行，不打扰主流程
        }
    }

    /// <summary>验收截图钩子：取一条真实数据弹写弹窗（仅 --db 副本库使用）。</summary>
    private async Task OpenDialogForCaptureAsync(string dialog)
    {
        if (_query is null || _writer is null) return;
        try
        {
            await OpenDialogForCaptureCoreAsync(dialog);
        }
        catch (Exception ex)
        {
            DatabaseError = $"验收弹窗打开失败：{ex.GetType().Name}: {ex.Message}";
        }
    }

    private async Task OpenDialogForCaptureCoreAsync(string dialog)
    {
        await Task.Delay(400); // 等首页渲染稳定

        var items = await _query!.GetAllAsync();
        ItemCardViewModel? Pick(Func<Core.Models.SiteItem, bool> pred) =>
            items.Where(pred).Select(i => new ItemCardViewModel(i)).FirstOrDefault();

        switch (dialog)
        {
            case "new":
                AppInteraction.Current.ShowNewItem(
                    this,
                    AppEnvironment.DialogType,
                    string.IsNullOrWhiteSpace(AppEnvironment.DialogText)
                        ? null
                        : new NewItemPrefill(AppEnvironment.DialogText!, AppEnvironment.DialogType ?? "task"));
                break;
            case "close":
                if (Pick(i => i.ItemType is "issue" or "task" && i.Status != "已闭环" && i.ClosedAt == "") is { } c1)
                    AppInteraction.Current.ShowCloseItem(this, c1);
                break;
            case "promote":
                if (Pick(i => i.ItemType == "note" && i.Archived == 0 && i.PromotedTo == "") is { } c2)
                    AppInteraction.Current.ShowPromoteItem(this, c2);
                break;
            case "complete":
                if (Pick(i => i.ItemType is "issue" or "task" && i.Status != "已闭环" && i.ClosedAt == "") is { } c3)
                {
                    var suggestion = await ((IWriteHost)this).PrefillAsync(c3.Text);
                    AppInteraction.Current.ShowCompleteItem(this, c3, suggestion);
                }
                break;
            case "postpone":
                if (Pick(i => i.ItemType is "issue" or "task" && i.Status != "已闭环" && i.ClosedAt == "") is { } c4)
                    AppInteraction.Current.ShowPostponeItem(this, c4);
                break;
            case "edit":
                if (Pick(i => i.ItemType is "issue" or "task" && i.Status != "已闭环" && i.ClosedAt == "") is { } c5)
                    AppInteraction.Current.ShowCompleteItemEdit(this, c5);
                break;
        }
    }

    private async Task LoadCountsAsync(CancellationToken cancellationToken)
    {
        if (_query is null) return;
        var items = await _query.GetAllAsync(cancellationToken);
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);

        var overdue = items.Count(i =>
            i.ItemType is "issue" or "task" &&
            i.Status != "已闭环" &&
            string.IsNullOrEmpty(i.ClosedAt) &&
            TimeText.DayOf(i.DueAt) is { } due && due < today);
        var openIssues = items.Count(i =>
            i.ItemType == "issue" && i.Status != "已闭环" && string.IsNullOrEmpty(i.ClosedAt));

        _navByKey["todo"].CountText = overdue > 0 ? overdue.ToString() : "";
        _navByKey["todo"].IsHot = overdue > 0;
        _navByKey["issues"].CountText = openIssues > 0 ? openIssues.ToString() : "";

        var nodes = await _query.GetProgressNodesAsync(cancellationToken);
        var leaves = nodes.Count(n => n.IsLeaf == 1);
        _navByKey["progress"].CountText = leaves > 0 ? leaves.ToString() : "";
        await RefreshTrayAttentionAsync();
    }
}
