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

    /// <summary>CR-B9：金标（设计\105）在「记录」与「工程进度」之间留一段组间距；本项为该组第一项。</summary>
    public bool StartsNewGroup { get; internal set; }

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
/// 主窗骨架（U1）：六项导航 + 页切换 +
/// 卷宗抽屉宿主 + 栏底同步状态点。Core 只读查询的唯一消费方；
/// F3 起兼作 IWriteHost：唯一写入口门面 + 写后整站刷新 + 回执 Toast + 双轨防撞探测。
/// </summary>
public sealed class MainViewModel : ViewModelBase, IWriteHost
{
    private static Brush NeutralDot => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    private static Brush CritDot => ThemeService.ResolveBrush("CritBrush", Brushes.Red);
    private static Brush GoodDot => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    private static Brush AccentDot => ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);

    private readonly Dictionary<string, object> _pages;
    private readonly Dictionary<string, NavItemViewModel> _navByKey;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _reminderTimer;
    private readonly AppSettingsService _appSettings = new();
    private IQueryService? _query;
    private IItemWriter? _writer;
    private IAuditLogStore? _auditLogStore;
    private ISiteWindowsCoreFactory? _coreFactory;
    private volatile bool _isStopping;
    private Task<ShutdownReport>? _stopDesktopServicesTask;

    // R7：AI 生命周期 / 手机+电脑同步编排 / 每日操作分别由宿主类承载（纯移动，行为不变）。
    private readonly AiSessionHost _aiHost;
    private readonly SyncHost _syncHost;
    private readonly DailyOperationsHost _dailyHost;

    public MainViewModel()
    {
        _navByKey = [];
        WorkNav = BuildGroup(null,
            ("workbench", "今日", "IconHome"),
            ("issues", "问题", "IconIssue"),
            ("tasks", "待办", "IconTodo"),
            ("stream", "记录", "IconNote"),
            ("progress", "工程进度", "IconProgress"),
            ("settings", "设置", "IconSettings"));
        ProjectNav = BuildGroup(null);
        SystemNav = BuildGroup(null);
        // 金标的分组断点：前四项是每天要看的，后两项是偶尔进的。
        _navByKey["progress"].StartsNewGroup = true;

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

        _aiHost = new AiSessionHost(
            () => _isStopping,
            () => Workbench,
            () => Issues);
        _syncHost = new SyncHost(
            () => _isStopping,
            _appSettings,
            ApplySyncSnapshot,
            reason => Settings?.ApplySyncUnavailable(reason),
            snapshot => Settings?.ApplyPeerSyncStatus(snapshot),
            () => EnsureDailyBackupAsync(),
            () => RefreshCoreAsync(),
            ShowToast,
            () => Workbench,
            (category, message) => DiagnosticLog.Default.Write(category, message),
            () => Progress?.RefreshImportPermission());
        _dailyHost = new DailyOperationsHost(
            () => _isStopping,
            () => _query,
            () => HasTrayAttention,
            attention =>
            {
                HasTrayAttention = attention;
                TrayAttentionChanged?.Invoke(attention);
            },
            ShowToast,
            error => DatabaseError = error,
            () => RefreshCoreAsync(),
            () => Settings,
            (category, message) => DiagnosticLog.Default.Write(category, message));

        NewItemCommand = new RelayCommand(_ => OpenNewItem());
        SyncNowCommand = new RelayCommand(async _ => await SyncNowAsync());
        CloseDrawerCommand = new RelayCommand(_ => IsDrawerOpen = false);

        _reminderTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _reminderTimer.Tick += async (_, _) => await _dailyHost.ScanRemindersAsync();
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
    /// <summary>CR-098：事项页容器（待办 + 问题库），见 设计\97。</summary>
    public ItemsHubViewModel? ItemsHub { get; private set; }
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
        private set
        {
            if (Set(ref _currentPage, value))
                Raise(nameof(IsBlazorPage));
        }
    }

    public bool IsBlazorPage => CurrentPage is WorkbenchViewModel
        or TimeStreamViewModel
        or ItemsHubViewModel
        or ProgressViewModel
        or SettingsViewModel;

    private string _pageTitle = "";
    /// <summary>
    /// CR-B8 删掉顶栏之后已无界面消费它（留着给窗口标题 / 诊断用）。
    /// **不要**再让任何东西依赖"它变了顺带发一次通知"——外壳换页头 wash 靠 <see cref="CurrentPage"/>，见 ShowPage。
    /// </summary>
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

    bool IWriteHost.IsAiConfigured => _aiHost.IsAiConfigured;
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
        AppInteraction.Current.ShowNewItem(
            this,
            string.IsNullOrWhiteSpace(prefill?.CanonicalType) ? prefill?.ItemType : prefill.CanonicalType,
            prefill);
    }

    public void ShowToast(string message)
    {
        ToastText = message;
        IsToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private Task<T> WithAiClientAsync<T>(
        Func<IAiClient, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken) =>
        _aiHost.WithClientAsync(action, cancellationToken);

    public async Task ReloadAiClientAsync(CancellationToken cancellationToken = default) =>
        await _aiHost.ReloadAiClientAsync(cancellationToken);

    public async Task<bool> TestAiAsync(CancellationToken cancellationToken = default) =>
        await _aiHost.WithClientAsync((client, token) => client.TestAsync(token), cancellationToken);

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
        // CR-B10：待办页此前**从来没有**被写后刷新过。TodoViewModel 自己的操作会就地 ApplyFilters，
        // 所以看不出来；但凡从外部写入（新建弹窗、列表底部行内新建、卷宗里改截止/优先级），
        // 待办列表就一直是旧的，要切页或等一次同步才更新。与 counts/workbench/stream 同级，无条件刷。
        _dirtyPages.Add("todo");
        if (ItemTypeSemantics.IsSiteIssue(written)) _dirtyPages.Add("issues");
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
            if (_dirtyPages.Remove("todo") && Todo is not null)
                await Todo.LoadAsync(CancellationToken.None);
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

    private void OnNavSelected(NavItemViewModel item)
    {
        if (item.Key is "issues" or "tasks" && ItemsHub is not null)
        {
            ItemsHub.RequestedMode = item.Key == "issues"
                ? ItemsHubViewModel.ModeIssues
                : ItemsHubViewModel.ModeTasks;
        }
        ShowPage(item.Key);
    }

    public void SelectPage(string key)
    {
        // 兼容旧入口：待办 / 问题现在是两个侧栏 key，共用两个既有页面组件，
        // 不再在内容区用顶部分段把两页合成一个入口。
        if (key is "todo" or "items")
        {
            if (ItemsHub is not null)
                ItemsHub.RequestedMode = ItemsHubViewModel.ModeTasks;
            key = "tasks";
        }
        else if (key is "issues" or "tasks")
        {
            if (ItemsHub is not null)
                ItemsHub.RequestedMode = key == "issues" ? ItemsHubViewModel.ModeIssues : ItemsHubViewModel.ModeTasks;
        }
        if (_navByKey.TryGetValue(key, out var nav))
        {
            nav.Select();
        }
        else if (key == "conflicts")
        {
            // 同步冲突保留为设置页内的隐藏入口，不占主六栏。
            ShowPage(key);
        }
    }

    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        foreach (var nav in WorkNav.Concat(ProjectNav).Concat(SystemNav))
        {
            nav.IsSelected = nav.Key == key;
        }
        // CR-B9 P1-1：问题 / 待办是两个侧栏 key，但共用同一个 ItemsHubViewModel 实例 ——
        // 引用没变，Set 就不发通知，外壳（AppShell.PageClass）算不出新的 page-issues / page-tasks，
        // 页头 wash 卡在上一页。这里显式补一次通知：切页永远等于"外壳重算一次"。
        var samePageInstance = ReferenceEquals(CurrentPage, page);
        CurrentPage = page;
        if (samePageInstance) Raise(nameof(CurrentPage));
        PageTitle = key switch
        {
            "workbench" => "今日",
            "issues" => "问题",
            "tasks" => "待办",
            "stream" => "记录",
            "progress" => "工程进度",
            "conflicts" => "同步冲突",
            "settings" => "设置",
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
        SelectPage(card.IsSiteIssue ? "issues" : "todo");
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

    /// <summary>
    /// CR-B10：列表底部输入行的写入口。只建"一行字就够"的两类；
    /// 缺的字段（截止 / 下一步 / 问题分类）由工作台的待补全建议接着追，这正是那条队列的用处。
    /// </summary>
    /// <param name="dueToday">
    /// 今日页专用。今日页只渲染「已逾期」「今天到期」两组 —— 不带截止的新建条目一条都不落在页面上，
    /// 用户敲完回车只看见一句 toast，东西像凭空消失了（其实躺在待办页）。To Do 里往「我的一天」加
    /// 一条就是加进今天，这里等价：今日页建的待办截止一律记今天（当天 00:00，与卷宗「今天」档位同源，
    /// DayOf 只比日期，不会算成逾期）。待办页与记录页不传，保持无截止。
    /// </param>
    public async Task QuickCreateAsync(string canonicalType, string text, bool dueToday = false)
    {
        var trimmed = (text ?? "").Trim();
        if (_writer is null || trimmed.Length == 0) return;
        if (canonicalType is not (ItemTypeSemantics.WorkTask or ItemTypeSemantics.WorkNote))
            throw new ArgumentException($"行内新建不支持 {canonicalType}；问题必须选分类，走新建弹窗。", nameof(canonicalType));

        var draft = new ItemDraft
        {
            CanonicalType = canonicalType,
            ItemType = ItemTypeSemantics.LegacyTypeProjection(canonicalType),
            Text = trimmed,
        };
        if (canonicalType is ItemTypeSemantics.WorkTask)
        {
            draft = draft with
            {
                CanonicalStatus = ItemTypeSemantics.Open,
                Status = ItemTypeSemantics.LegacyStatusProjection(ItemTypeSemantics.Open),
                Priority = "跟进",
            };
            if (dueToday)
            {
                var midnight = new DateTimeOffset(TimeText.SiteNow().Date, TimeText.SiteOffset);
                draft = draft with { DueAt = TimeText.ToIso(midnight) };
            }
        }

        var created = await _writer.CreateAsync(draft);
        ShowToast(canonicalType is ItemTypeSemantics.WorkTask ? "已添加待办" : "已添加记录");
        await RefreshAfterItemWriteAsync(created);
    }

    /// <summary>启动：迁移/查询 → W3-B 提醒、备份、同步调度 → 页面与托盘状态。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(AppEnvironment.DatabasePath))
        {
            DatabaseError = DatabasePathPolicy.DescribeMissingDatabase(
                AppEnvironment.DatabasePath,
                AppEnvironment.UsedDefaultDatabasePath)
                ?? $"未找到数据库：{AppEnvironment.DatabasePath}（可用 --db 或 SITE_WINDOWS_DB 指定）";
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
            var reminder = factory.OpenReminderService(AppEnvironment.DatabasePath);
            var maintenance = factory.OpenMaintenanceService(AppEnvironment.DatabasePath);
            var recurrenceService = factory.OpenRecurrenceService(AppEnvironment.DatabasePath);
            _auditLogStore = factory.OpenAuditLogStore(AppEnvironment.DatabasePath);
            _dailyHost.Attach(reminder, maintenance, recurrenceService);
            _syncHost.CoreFactory = factory;
            try
            {
                await _aiHost.ReloadAiClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping)
            {
                throw;
            }
            catch
            {
                // AI 配置损坏不能阻断本地数据库与桌面常驻能力；
                // 用一个保证不存在的配置路径取得 Core 的未配置客户端，让各页展示降级文案。
                await _aiHost.EnsureDisabledClientAfterFailureAsync(factory, cancellationToken);
            }
            Dossier.Host = this;
            Dossier.RequestClose = () => IsDrawerOpen = false;

            Stream = new TimeStreamViewModel(this, OpenDossier);
            Workbench = new WorkbenchViewModel(this, OpenDossier);
            Todo = new TodoViewModel(this, OpenDossier);
            Issues = new IssuesViewModel(this, OpenDossier);
            Progress = new ProgressViewModel(
                _query,
                factory.OpenProgressNodeWriter(AppEnvironment.DatabasePath),
                factory.OpenProgressImportService(AppEnvironment.DatabasePath),
                new BlazorProgressPageInteraction(new ProgressPageInteraction()),
                OpenDossier,
                () => _appSettings.MultiEndpointEnabled,
                () => _appSettings.PeerRole);
            SyncConflicts = new SyncConflictViewModel(
                factory.OpenSyncConflictService(AppEnvironment.DatabasePath),
                message => AppInteraction.Current.Confirm(message, "同步冲突"));
            _pages["stream"] = Stream;
            _pages["workbench"] = Workbench;
            ItemsHub = new ItemsHubViewModel(Todo, Issues);
            _pages["items"] = ItemsHub;
            _pages["tasks"] = ItemsHub;
            _pages["issues"] = ItemsHub;
            _pages["progress"] = Progress;
            _pages["conflicts"] = SyncConflicts;
            var peerDeviceService = factory.OpenPeerDeviceService(AppEnvironment.DatabasePath);
            var peerSync = new PeerSyncCoordinator(
                factory.OpenPeerC2CService(AppEnvironment.DatabasePath, AppEnvironment.SyncConfigPath),
                peerDeviceService,
                () => _appSettings.MultiEndpointEnabled,
                () => _appSettings.PeerRole,
                TimeSpan.FromMinutes(2));
            _syncHost.AttachPeerSync(peerSync);
            Settings = new SettingsViewModel(
                this,
                _appSettings,
                recurrenceService,
                _auditLogStore!,
                peerDeviceService,
                peerSync);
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

            await _dailyHost.ReconcileBackupsOnceAsync(cancellationToken);
            await _dailyHost.EnsureDailyOperationsAsync(cancellationToken);
            if (!_isStopping)
            {
                _syncHost.Start(factory);
                _reminderTimer.Start();
                if (AppEnvironment.DemoToastKind is null)
                    await _dailyHost.ScanRemindersAsync();
            }

            // 验收钩子必须放在启动扫描之后，模拟的是“应用已跨过午夜”的稳定状态；
            // 否则启动提醒扫描会立刻消耗这次跨日门禁，无法验证后续首次操作。
            if (!_isStopping && AppEnvironment.SimulateCrossDayOperation)
            {
                var yesterday = DateOnly.FromDateTime(TimeText.SiteNow().DateTime).AddDays(-1);
                _dailyHost.SimulateCrossDay(yesterday);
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
        bool waitForTurn = false) =>
        await _aiHost.RefreshAiSurfacesAsync(cancellationToken, waitForTurn);

    public async Task ApplyPeerConfigurationChangedAsync() =>
        await _syncHost.ApplyPeerConfigurationChangedAsync();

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

    public Task<SyncAttemptOutcome> SyncNowWithOutcomeAsync() =>
        _syncHost.SyncNowWithOutcomeAsync();

    public Task<ShutdownReport> StopDesktopServicesAsync(CancellationToken cancellationToken = default) =>
        _stopDesktopServicesTask ??= StopDesktopServicesCoreAsync(cancellationToken);

    private Task<ShutdownReport> StopDesktopServicesCoreAsync(CancellationToken cancellationToken)
    {
        // 前置动作必须同步先做，且不进步骤表：它们瞬时完成，且要先挡住新的后台写入。
        _isStopping = true;
        _aiHost.CancelLifetime();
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
    /// R7：各步骤主体原样移至对应宿主（纯移动），顺序与 gate 语义零改动。
    /// </summary>
    private IReadOnlyList<ShutdownStep> BuildShutdownSteps() =>
    [
        new ShutdownStep("提醒扫描收尾", async ct => await _dailyHost.WaitReminderGateAsync(ct)),
        new ShutdownStep("每日备份收尾", async ct => await _dailyHost.WaitBackupGateAsync(ct)),
        new ShutdownStep("结算写入收尾", async ct => await _dailyHost.WaitSettlementGateAsync(ct)),
        new ShutdownStep("手机同步停止", async ct => await _syncHost.StopPhoneSyncWithGateAsync(ct)),
        new ShutdownStep("电脑间同步停止", async _ => await _syncHost.StopPeerSyncAsync()),
        new ShutdownStep("AI 请求收尾", async ct => await _aiHost.WaitForIdleAsync(ct)),
        new ShutdownStep("AI 客户端释放", async ct => await _aiHost.DisposeClientsAsync(ct)),
    ];

    /// <summary>
    /// W3/W4 共用的跨日门禁：当天首个入口先检查备份，再结算周期规则。
    /// 保留旧方法名供同步调度和窗口事件调用，语义已扩展为全部每日操作。
    /// </summary>
    public Task EnsureDailyBackupAsync() => _dailyHost.EnsureDailyBackupAsync();

    public async Task BackupNowAsync() => await _dailyHost.BackupNowAsync();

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
            if (!ItemTypeSemantics.IsTodo(item) || ItemTypeSemantics.IsClosed(item)) continue;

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
                    ItemTypeSemantics.IsTodo(item) &&
                    !ItemTypeSemantics.IsClosed(item) &&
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
                        : new NewItemPrefill(AppEnvironment.DialogText!, AppEnvironment.DialogType ?? ItemTypeSemantics.WorkTask));
                break;
            case "close":
                if (Pick(i => ItemTypeSemantics.CanClose(i) && !ItemTypeSemantics.IsClosed(i)) is { } c1)
                    AppInteraction.Current.ShowCloseItem(this, c1);
                break;
            case "promote":
                if (Pick(ItemTypeSemantics.CanPromote) is { } c2)
                    AppInteraction.Current.ShowPromoteItem(this, c2);
                break;
            case "complete":
                if (Pick(i => ItemTypeSemantics.CanClose(i) && !ItemTypeSemantics.IsClosed(i)) is { } c3)
                {
                    var suggestion = await ((IWriteHost)this).PrefillAsync(c3.Text);
                    AppInteraction.Current.ShowCompleteItem(this, c3, suggestion);
                }
                break;
            case "postpone":
                if (Pick(i => ItemTypeSemantics.CanClose(i) && !ItemTypeSemantics.IsClosed(i)) is { } c4)
                    AppInteraction.Current.ShowPostponeItem(this, c4);
                break;
            case "edit":
                if (Pick(i => ItemTypeSemantics.CanClose(i) && !ItemTypeSemantics.IsClosed(i)) is { } c5)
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
            ItemTypeSemantics.IsTodo(i) &&
            !ItemTypeSemantics.IsClosed(i) &&
            TimeText.DayOf(i.DueAt) is { } due && due < today);
        var openItems = items.Count(i =>
            ItemTypeSemantics.IsTodo(i) && !ItemTypeSemantics.IsClosed(i));

        var openIssues = items.Count(i =>
            ItemTypeSemantics.IsSiteIssue(i) && !ItemTypeSemantics.IsClosed(i));

        _navByKey["tasks"].CountText = openItems > 0 ? openItems.ToString() : "";
        _navByKey["tasks"].IsHot = overdue > 0;
        _navByKey["issues"].CountText = openIssues > 0 ? openIssues.ToString() : "";
        _navByKey["issues"].IsHot = false;

        // 主六栏只给问题 / 待办显示角标；今日无数字，工程进度不挂节点总数。
        _navByKey["progress"].CountText = "";
        await _dailyHost.RefreshTrayAttentionAsync();
    }
}
