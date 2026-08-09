using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Views;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>待办网格行：完成圈｜标题+下一步｜状态｜提醒｜截止｜操作（写操作均占位）。</summary>
public sealed class TodoRowViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string TypeLabel { get; init; }
    public required string NextActionText { get; init; }
    public required bool NextActionIsWarning { get; init; }
    public required string StatusText { get; init; }
    public required Brush StatusDot { get; init; }
    /// <summary>提醒列：remind_at「8-8 08:00」，空显「—」。</summary>
    public required string RemindText { get; init; }
    /// <summary>截止列：due_at「8-12」，空显「—」；逾期红色。</summary>
    public required string DueText { get; init; }
    public bool IsLate { get; init; }
    public required string PriorityText { get; init; }
    public bool HasPriority => PriorityText.Length > 0;
    public ICommand? RingCommand { get; set; }
    public ICommand? StatusCommand { get; set; }
    public ICommand? PriorityCommand { get; set; }
    public ICommand? OpenCommand { get; set; }
}

/// <summary>四时间分组之一：已逾期/今天/未来/无时间（组内 due_at 升序）。</summary>
public sealed class TodoGroupViewModel
{
    public required string Title { get; init; }
    public required IReadOnlyList<TodoRowViewModel> Rows { get; init; }
    public int Count => Rows.Count;
    public string CountText => $"{Count} 条";
    /// <summary>已逾期组标题红色。</summary>
    public bool IsLateGroup { get; init; }
}

/// <summary>底部已完成折叠区行：按 closed_at 倒序，显闭环用时天数。</summary>
public sealed class CompletedRowViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string TypeLabel { get; init; }
    public required string ClosedText { get; init; }
    /// <summary>闭环用时天数 = closed_at − created_at（02§五）。</summary>
    public required string DaysText { get; init; }
    public required string ResultText { get; init; }
    public bool HasResult => ResultText.Length > 0;
    public ICommand? OpenCommand { get; set; }
}

/// <summary>
/// 待办管理（U4）：四时间分组网格 + 提醒列 + 类型/状态/优先级筛选 +
/// 底部已完成折叠区。行内改状态/优先级、完成圈、批量操作全部占位弹窗（写路径 F3 接入）。
/// </summary>
public sealed class TodoViewModel : ViewModelBase
{
    private const string All = "全部";

    private readonly IQueryService _query;
    private readonly Action<ItemCardViewModel> _openDossier;
    private List<SiteItem> _open = [];
    private List<SiteItem> _closed = [];
    private bool _loaded;

    public TodoViewModel(IQueryService query, Action<ItemCardViewModel> openDossier)
    {
        _query = query;
        _openDossier = openDossier;
    }

    public ObservableCollection<TodoGroupViewModel> Groups { get; } = [];
    public ObservableCollection<CompletedRowViewModel> CompletedRows { get; } = [];

    public ObservableCollection<string> TypeOptions { get; } = [All, "问题", "任务"];
    public ObservableCollection<string> StatusOptions { get; } = [All, "未处理", "跟进中"];
    public ObservableCollection<string> PriorityOptions { get; } = [All, "督办", "跟进", "记录"];

    private string _typeFilter = All;
    public string TypeFilter
    {
        get => _typeFilter;
        set { if (Set(ref _typeFilter, value)) ApplyFilters(); }
    }

    private string _statusFilter = All;
    public string StatusFilter
    {
        get => _statusFilter;
        set { if (Set(ref _statusFilter, value)) ApplyFilters(); }
    }

    private string _priorityFilter = All;
    public string PriorityFilter
    {
        get => _priorityFilter;
        set { if (Set(ref _priorityFilter, value)) ApplyFilters(); }
    }

    private bool _isEmpty = true;
    public bool IsEmpty
    {
        get => _isEmpty;
        private set => Set(ref _isEmpty, value);
    }

    private string _summaryText = "";
    public string SummaryText
    {
        get => _summaryText;
        private set => Set(ref _summaryText, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    private bool _isCompletedExpanded;
    public bool IsCompletedExpanded
    {
        get => _isCompletedExpanded;
        set => Set(ref _isCompletedExpanded, value);
    }

    private string _completedToggleText = "展开";
    public string CompletedToggleText
    {
        get => _completedToggleText;
        private set => Set(ref _completedToggleText, value);
    }

    private string _completedCountText = "";
    public string CompletedCountText
    {
        get => _completedCountText;
        private set => Set(ref _completedCountText, value);
    }

    // ══ 命令：打开卷宗真实；写路径全部占位（F3） ══
    private ICommand? _openCommand;
    public ICommand OpenCommand => _openCommand ??= new RelayCommand(p =>
    {
        if (p is TodoRowViewModel r) _openDossier(r.Card);
        else if (p is CompletedRowViewModel c) _openDossier(c.Card);
    });

    private ICommand? _ringCommand;
    public ICommand RingCommand => _ringCommand ??= new RelayCommand(_ =>
        PlaceholderWindow.Show("完成闭环", "完成圈闭环（闭环必填 result，含「不办了」）将在 F3 交付，本阶段仅占位。"));

    private ICommand? _statusCommand;
    public ICommand StatusCommand => _statusCommand ??= new RelayCommand(_ =>
        PlaceholderWindow.Show("行内改状态", "行内状态下拉（未处理/跟进中/已闭环，走 timeline 追加）将在 F3 交付，本阶段仅占位。"));

    private ICommand? _priorityCommand;
    public ICommand PriorityCommand => _priorityCommand ??= new RelayCommand(_ =>
        PlaceholderWindow.Show("行内改优先级", "行内优先级下拉（督办/跟进/记录）将在 F3 交付，本阶段仅占位。"));

    private ICommand? _batchCommand;
    public ICommand BatchCommand => _batchCommand ??= new RelayCommand(_ =>
        PlaceholderWindow.Show("批量改优先级", "勾选多条后批量改优先级将在 F3 交付，本阶段仅占位。"));

    private ICommand? _toggleCompletedCommand;
    public ICommand ToggleCompletedCommand => _toggleCompletedCommand ??= new RelayCommand(_ =>
    {
        IsCompletedExpanded = !IsCompletedExpanded;
        CompletedToggleText = IsCompletedExpanded ? "收起" : "展开";
    });

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        ErrorText = "";
        try
        {
            var items = await _query.GetAllAsync(cancellationToken);
            _open = items
                .Where(i => i.ItemType is "issue" or "task" &&
                            i.Status != "已闭环" && string.IsNullOrEmpty(i.ClosedAt))
                .ToList();
            _closed = items
                .Where(i => i.ItemType is "issue" or "task" &&
                            (i.Status == "已闭环" || !string.IsNullOrEmpty(i.ClosedAt)))
                .OrderByDescending(i => i.ClosedAt, StringComparer.Ordinal)
                .ToList();
            BuildCompleted();
            _loaded = true;
            ApplyFilters();
        }
        catch (Exception ex)
        {
            ErrorText = $"待办数据读取失败：{ex.Message}";
        }
    }

    private void ApplyFilters()
    {
        if (!_loaded) return;
        var today = DateOnly.FromDateTime(DateTime.Today);

        var typeKey = TypeFilter switch { "问题" => "issue", "任务" => "task", _ => (string?)null };
        var filtered = _open.Where(i =>
            (typeKey is null || i.ItemType == typeKey) &&
            (StatusFilter == All || i.Status == StatusFilter) &&
            (PriorityFilter == All || i.Priority == PriorityFilter)).ToList();

        List<SiteItem> Bucket(Func<DateOnly?, bool> pred) => filtered
            .Where(i => pred(Services.TimeText.DayOf(i.DueAt)))
            .OrderBy(i => i.DueAt == "" ? "9999" : i.DueAt, StringComparer.Ordinal)
            .ToList();

        Groups.Clear();
        AddGroup("已逾期", Bucket(d => d is { } x && x < today), isLateGroup: true);
        AddGroup("今天", Bucket(d => d == today), isLateGroup: false);
        AddGroup("未来", Bucket(d => d is { } x && x > today), isLateGroup: false);
        AddGroup("无时间", Bucket(d => d is null), isLateGroup: false);

        var shown = Groups.Sum(g => g.Count);
        SummaryText = shown == _open.Count ? $"共 {_open.Count} 条未闭环" : $"筛选出 {shown} / {_open.Count} 条";
        IsEmpty = shown == 0;

        void AddGroup(string title, List<SiteItem> rows, bool isLateGroup)
        {
            if (rows.Count == 0) return;
            Groups.Add(new TodoGroupViewModel
            {
                Title = title,
                IsLateGroup = isLateGroup,
                Rows = rows.Select(i => MakeRow(i, today)).ToList(),
            });
        }
    }

    private TodoRowViewModel MakeRow(SiteItem i, DateOnly today)
    {
        var card = new ItemCardViewModel(i);
        var dueDay = Services.TimeText.DayOf(i.DueAt);
        return new TodoRowViewModel
        {
            Card = card,
            Title = card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
            TypeLabel = card.TypeLabel,
            NextActionText = card.NextActionText,
            NextActionIsWarning = card.NextActionIsWarning,
            StatusText = card.StatusText,
            StatusDot = card.StatusDot,
            RemindText = Services.TimeText.Parse(i.RemindAt) is { } r ? $"{r.Month}-{r.Day} {r:HH:mm}" : "—",
            DueText = dueDay is { } d ? $"{d.Month}-{d.Day}" : "—",
            IsLate = dueDay is { } dd && dd < today,
            PriorityText = i.Priority,
            RingCommand = RingCommand,
            StatusCommand = StatusCommand,
            PriorityCommand = PriorityCommand,
            OpenCommand = OpenCommand,
        };
    }

    private void BuildCompleted()
    {
        CompletedRows.Clear();
        foreach (var i in _closed)
        {
            var card = new ItemCardViewModel(i);
            var closedDay = Services.TimeText.DayOf(i.ClosedAt);
            var createdDay = Services.TimeText.DayOf(i.CreatedAt);
            var days = closedDay is { } c && createdDay is { } a ? c.DayNumber - a.DayNumber : (int?)null;
            CompletedRows.Add(new CompletedRowViewModel
            {
                Card = card,
                Title = card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                TypeLabel = card.TypeLabel,
                ClosedText = closedDay is { } d ? $"闭环 {d.Month}-{d.Day}" : "闭环 —",
                DaysText = days is { } n ? $"用时 {n} 天" : "用时 —",
                ResultText = card.ResultText,
                OpenCommand = OpenCommand,
            });
        }
        CompletedCountText = $"{CompletedRows.Count} 条";
    }
}
