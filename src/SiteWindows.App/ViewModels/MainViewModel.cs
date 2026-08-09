using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.App.Views;
using SiteWindows.Core;
using SiteWindows.Core.Contracts;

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
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (Set(ref _isSelected, value) && value) _onSelected(this);
        }
    }
}

/// <summary>F0 空壳页（F2/F3 交付的六页）。</summary>
public sealed class PlaceholderPageViewModel
{
    public required string Title { get; init; }
    public required string MilestoneNote { get; init; }
}

/// <summary>
/// 主窗骨架（U1）：三组八项导航 + 顶栏（页名/日期/立即同步/新建）+ 页切换 +
/// 卷宗抽屉宿主 + 栏底同步状态点。Core 只读查询的唯一消费方。
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    private static readonly SolidColorBrush NeutralDot = Frozen("#9AA0A6");
    private static readonly SolidColorBrush CritDot = Frozen("#C0392F");

    private static SolidColorBrush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private readonly Dictionary<string, object> _pages;
    private readonly Dictionary<string, NavItemViewModel> _navByKey;
    private IQueryService? _query;

    public MainViewModel()
    {
        _navByKey = [];
        WorkNav = BuildGroup(null,
            ("workbench", "今日工作台", "IconHome"),
            ("stream", "时间流", "IconClock"),
            ("todo", "待办管理", "IconTodo"),
            ("issues", "问题库", "IconIssue"),
            ("calendar", "日历", "IconCalendar"));
        ProjectNav = BuildGroup("工程",
            ("progress", "工程进度", "IconProgress"));
        SystemNav = BuildGroup("系统",
            ("recurrence", "周期规则", "IconRecurrence"),
            ("settings", "设置与同步", "IconSettings"));

        Dossier = new DossierViewModel();

        _pages = new Dictionary<string, object>
        {
            ["progress"] = new PlaceholderPageViewModel { Title = "工程进度", MilestoneNote = "后续里程碑交付（节点表 / 关联事项 / 滞后红标）" },
            ["recurrence"] = new PlaceholderPageViewModel { Title = "周期规则", MilestoneNote = "F3 交付（规则列表 / 新建表单 / AI 建议条）" },
            ["settings"] = new PlaceholderPageViewModel { Title = "设置与同步", MilestoneNote = "F3 交付（同步区 / AI 区 / 系统区）" },
        };

        TodayText = TimeText.DayTitle(DateOnly.FromDateTime(DateTime.Today));
        SyncDot = NeutralDot;
        SyncStatusText = "同步未接入 · W2 交付";

        NewItemCommand = new RelayCommand(_ => PlaceholderWindow.Show(
            "新建事项（Ctrl+M）", "录入弹窗将在 F3 交付：先选类型、字段随类型变、必填仅 2~3 项、AI 嗅探旁路建议，本阶段仅占位。"));
        SyncNowCommand = new RelayCommand(_ => PlaceholderWindow.Show(
            "立即同步", "云盘同步通道（WebDAV、每 2 分钟自动拉取、顶栏 + 托盘双入口）将在 W2 交付，本阶段仅占位。"));
        CloseDrawerCommand = new RelayCommand(_ => IsDrawerOpen = false);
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
    public CalendarViewModel? Calendar { get; private set; }
    public WorkbenchViewModel? Workbench { get; private set; }
    public TodoViewModel? Todo { get; private set; }
    public IssuesViewModel? Issues { get; private set; }
    public DossierViewModel Dossier { get; }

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

    private string _databaseError = "";
    public string DatabaseError
    {
        get => _databaseError;
        private set => Set(ref _databaseError, value);
    }

    public ICommand NewItemCommand { get; }
    public ICommand SyncNowCommand { get; }
    public ICommand CloseDrawerCommand { get; }

    private void OnNavSelected(NavItemViewModel item) => ShowPage(item.Key);

    public void SelectPage(string key)
    {
        if (_navByKey.TryGetValue(key, out var nav)) nav.IsSelected = true;
    }

    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        CurrentPage = page;
        PageTitle = page switch
        {
            PlaceholderPageViewModel p => p.Title,
            WorkbenchViewModel => "今日工作台",
            TimeStreamViewModel => "时间流",
            TodoViewModel => "待办管理",
            IssuesViewModel => "问题库",
            CalendarViewModel => "日历",
            _ => "",
        };
        IsDrawerOpen = false;
    }

    /// <summary>打开卷宗抽屉（时间流卡片与当日面板条目共用，只读）。</summary>
    public void OpenDossier(ItemCardViewModel card)
    {
        IsDrawerOpen = true;
        if (_query is not null) _ = Dossier.LoadAsync(_query, card);
    }

    /// <summary>
    /// 启动流程：Core 迁移器把库幂等升到 v1.2（读库前提）→ 只读打开 →
    /// 计数角标 → 时间流 / 日历数据。
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(AppEnvironment.DatabasePath))
        {
            DatabaseError = $"未找到数据库：{AppEnvironment.DatabasePath}（可用 --db 或 SITE_WINDOWS_DB 指定）";
            SyncDot = CritDot;
            SyncStatusText = "库未找到";
            SelectPage(AppEnvironment.InitialPage ?? "workbench");
            return;
        }

        try
        {
            var factory = new SiteWindowsCoreFactory();
            await factory.CreateMigrator(AppEnvironment.DatabasePath).MigrateAsync(cancellationToken);
            _query = factory.OpenReadOnly(AppEnvironment.DatabasePath);

            Stream = new TimeStreamViewModel(_query, OpenDossier);
            Calendar = new CalendarViewModel(_query, OpenDossier);
            Workbench = new WorkbenchViewModel(_query, OpenDossier);
            Todo = new TodoViewModel(_query, OpenDossier);
            Issues = new IssuesViewModel(_query, OpenDossier);
            _pages["stream"] = Stream;
            _pages["calendar"] = Calendar;
            _pages["workbench"] = Workbench;
            _pages["todo"] = Todo;
            _pages["issues"] = Issues;
            Raise(nameof(Stream));
            Raise(nameof(Calendar));
            Raise(nameof(Workbench));
            Raise(nameof(Todo));
            Raise(nameof(Issues));

            await LoadCountsAsync(cancellationToken);
            await Stream.LoadAsync(cancellationToken);
            await Calendar.InitializeAsync(cancellationToken);
            await Workbench.LoadAsync(cancellationToken);
            await Todo.LoadAsync(cancellationToken);
            await Issues.LoadAsync(cancellationToken);

            // 验收辅助：--search 预设时间流搜索词
            if (AppEnvironment.InitialSearch is { } search) Stream.SearchText = search;
        }
        catch (Exception ex)
        {
            DatabaseError = $"数据库打开失败：{ex.Message}";
            SyncDot = CritDot;
            SyncStatusText = "库打开失败";
        }

        SelectPage(AppEnvironment.InitialPage ?? "workbench");

        // 验收辅助：--open-first 在页面选定后自动打开首条卷宗
        if (AppEnvironment.OpenFirstCard &&
            Stream?.Sections.FirstOrDefault()?.Items.FirstOrDefault() is { } first)
            OpenDossier(first);
    }

    private async Task LoadCountsAsync(CancellationToken cancellationToken)
    {
        if (_query is null) return;
        var items = await _query.GetAllAsync(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.Today);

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
    }
}
