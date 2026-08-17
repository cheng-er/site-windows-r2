using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>待办网格行（F3）：完成圈｜标题+下一步｜状态下拉｜提醒｜截止｜优先级下拉｜打开；首列勾选供批量改优先级。</summary>
public sealed class TodoRowViewModel : ViewModelBase
{
    private static Brush GoodDot => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    private static Brush AccentDot => ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);
    private static Brush NeutralDot => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);

    private readonly TodoViewModel _owner;
    private string _selectedStatus;
    private string _selectedPriority;
    private bool _suppressCombo;
    private bool _isChecklistExpanded;
    private string _checklistErrorText = "";

    public TodoRowViewModel(
        TodoViewModel owner,
        ItemCardViewModel card,
        string title,
        string remindText,
        string dueText,
        bool isLate,
        bool isDueToday,
        bool isChecklistExpanded)
    {
        _owner = owner;
        Card = card;
        Title = title;
        TypeLabel = card.TypeLabel;
        NextActionText = card.NextActionText;
        NextActionIsWarning = card.NextActionIsWarning;
        RemindText = remindText;
        DueText = dueText;
        IsLate = isLate;
        IsDueToday = isDueToday;
        HasDue = dueText is not "" and not "—";
        _selectedStatus = card.StatusText;
        _selectedPriority = card.Model.Priority;
        StatusDot = DotOf(card.CanonicalStatus);
        _isChecklistExpanded = isChecklistExpanded;
        ChecklistSteps = card.NextSteps
            .Select((step, index) => new ChecklistStepViewModel(
                index,
                step,
                checklistStep => _owner.HandleChecklistStepToggleAsync(this, checklistStep)))
            .ToList();
        ToggleChecklistCommand = new RelayCommand(_ =>
        {
            IsChecklistExpanded = !IsChecklistExpanded;
            if (!IsChecklistExpanded) ChecklistErrorText = "";
        });
    }

    public ItemCardViewModel Card { get; }
    public string Title { get; }
    public string TypeLabel { get; }
    public string NextActionText { get; }
    public bool NextActionIsWarning { get; }
    public bool HasChecklist => Card.HasNextSteps;
    public IReadOnlyList<ChecklistStepViewModel> ChecklistSteps { get; }
    public string NextStepProgressText => Card.NextStepProgressText;
    public string ChecklistToggleText => IsChecklistExpanded ? "收起" : "展开";

    public bool IsChecklistExpanded
    {
        get => _isChecklistExpanded;
        private set
        {
            if (Set(ref _isChecklistExpanded, value))
            {
                _owner.SetChecklistExpanded(Card.Id, value);
                Raise(nameof(ChecklistToggleText));
            }
        }
    }

    /// <summary>正常闭环被 Core 硬拦时原样显示，并强制展开行内清单。</summary>
    public string ChecklistErrorText
    {
        get => _checklistErrorText;
        private set => Set(ref _checklistErrorText, value);
    }

    public ICommand ToggleChecklistCommand { get; }

    public void ShowChecklistGuard(int incompleteCount)
    {
        IsChecklistExpanded = true;
        ChecklistErrorText = $"还有 {incompleteCount} 条下一步未完成";
    }

    public void SetChecklistError(string message)
    {
        IsChecklistExpanded = true;
        ChecklistErrorText = message;
    }
    /// <summary>提醒列：remind_at「8-8 08:00」，空显「—」。</summary>
    public string RemindText { get; }
    /// <summary>截止列：due_at「8-12」，空显「—」；逾期红色。</summary>
    public string DueText { get; }
    public bool IsLate { get; }
    public bool IsDueToday { get; }
    public bool HasDue { get; }
    public bool IsHighPriority => _selectedPriority == "督办";
    public bool IsMediumPriority => _selectedPriority == "跟进";
    public string KindMeta => $"{TypeLabel} · {SelectedStatus}";
    public string NextLineText => NextActionIsWarning
        ? "缺下一步"
        : HasChecklist && ChecklistSteps.Count > 0
            // B5-F 收尾：进度由 meta 行末的徽标按钮单独显示，这里不再重复一遍。
            ? ChecklistSteps[0].Text
            : NextActionText;

    public static IReadOnlyList<string> StatusChoices { get; } = ItemTypeSemantics.NonTerminalLifecycleChoices
        .Select(choice => choice.Label)
        .ToArray();
    public static IReadOnlyList<string> PriorityChoices { get; } = ["督办", "跟进", "记录"];

    /// <summary>行内状态下拉只编辑四个非终态；DONE/CANCELLED 必须经过专用闭环路径。</summary>
    public string SelectedStatus
    {
        get => _selectedStatus;
        set
        {
            if (_suppressCombo || value == _selectedStatus) return;
            var previous = _selectedStatus;
            _selectedStatus = value;
            Raise();
            _ = _owner.HandleStatusChangeAsync(this, value, previous);
        }
    }

    /// <summary>行内优先级下拉（F3）：选择变更即走 PatchAsync。</summary>
    public string SelectedPriority
    {
        get => _selectedPriority;
        set
        {
            if (_suppressCombo || value == _selectedPriority) return;
            var previous = _selectedPriority;
            _selectedPriority = value;
            Raise();
            _ = _owner.HandlePriorityChangeAsync(this, value, previous);
        }
    }

    private Brush _statusDot = NeutralDot;
    public Brush StatusDot
    {
        get => _statusDot;
        private set => Set(ref _statusDot, value);
    }

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (Set(ref _isChecked, value))
            {
                Raise(nameof(ShowBatchCheck));
                _owner.RowCheckChanged();
            }
        }
    }

    /// <summary>批量勾选默认隐身，悬停/已选/进入批量态才画出方框，避免和完成圈抢主视觉。</summary>
    public bool ShowBatchCheck => IsChecked || _owner.HasSelection;

    public void NotifyBatchCheck() => Raise(nameof(ShowBatchCheck));

    /// <summary>写入成功后就地刷新行显示（不触发下拉变更处理）。</summary>
    public void ApplyWritten(SiteItem item)
    {
        _suppressCombo = true;
        _selectedStatus = ItemTypeSemantics.StatusLabel(item);
        _selectedPriority = item.Priority;
        _suppressCombo = false;
        Raise(nameof(SelectedStatus));
        Raise(nameof(SelectedPriority));
        Raise(nameof(KindMeta));
        Raise(nameof(IsHighPriority));
        Raise(nameof(IsMediumPriority));
        StatusDot = DotOf(ItemTypeSemantics.EffectiveCanonicalStatus(item));
    }

    /// <summary>写失败 / 转弹窗时把下拉显示拨回原值。</summary>
    public void RevertCombos(string status, string priority)
    {
        _suppressCombo = true;
        _selectedStatus = status;
        _selectedPriority = priority;
        _suppressCombo = false;
        Raise(nameof(SelectedStatus));
        Raise(nameof(SelectedPriority));
        Raise(nameof(KindMeta));
        Raise(nameof(IsHighPriority));
        Raise(nameof(IsMediumPriority));
    }

    private static Brush DotOf(string canonicalStatus) => canonicalStatus switch
    {
        ItemTypeSemantics.Done or ItemTypeSemantics.Cancelled => GoodDot,
        ItemTypeSemantics.FollowUp or ItemTypeSemantics.InProgress or ItemTypeSemantics.Waiting => AccentDot,
        _ => NeutralDot,
    };

    public ICommand? RingCommand { get; set; }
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
/// 待办管理（U4）：四时间分组网格 + 提醒列 + 类型/状态/优先级筛选 + 底部已完成折叠区。
/// F3 行内快捷写：状态/优先级下拉、勾选批量改优先级，全部经 IWriteHost.Writer 接真；
/// 操作后行内即时刷新（就地更新或内存重筛），其余页面经 RefreshOthersAsync。
/// </summary>
public sealed class TodoViewModel : ViewModelBase
{
    private const string All = "全部";

    private readonly IWriteHost _host;
    private readonly Action<ItemCardViewModel> _openDossier;
    private List<SiteItem> _open = [];
    private List<SiteItem> _closed = [];
    private readonly HashSet<string> _expandedChecklistItemIds = [];
    private bool _loaded;

    public TodoViewModel(IWriteHost host, Action<ItemCardViewModel> openDossier)
    {
        _host = host;
        _openDossier = openDossier;
    }

    public ObservableCollection<TodoGroupViewModel> Groups { get; } = [];
    public ObservableCollection<CompletedRowViewModel> CompletedRows { get; } = [];

    // CR-098（设计\97 §二.3）：待办只放任务。现场问题只在事项页「问题」侧，这里不再列出、不再筛。
    public ObservableCollection<string> TypeOptions { get; } = [All, "日常提醒", "工作任务"];
    public ObservableCollection<string> StatusOptions { get; } = [
        All,
        .. ItemTypeSemantics.NonTerminalLifecycleChoices.Select(choice => choice.Label),
    ];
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

    private int _openCount;
    /// <summary>CR-098：事项页左栏「任务 N」用的未闭环计数。</summary>
    public int OpenCount
    {
        get => _openCount;
        private set => Set(ref _openCount, value);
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

    // ══ 批量改优先级（勾选行后出现批量条） ══
    public ObservableCollection<string> BatchPriorityOptions { get; } = ["督办", "跟进", "记录"];

    private string? _selectedBatchPriority;
    public string? SelectedBatchPriority
    {
        get => _selectedBatchPriority;
        set
        {
            if (Set(ref _selectedBatchPriority, value)) Raise(nameof(CanApplyBatch));
        }
    }

    private int _selectedCount;
    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (Set(ref _selectedCount, value))
            {
                Raise(nameof(HasSelection));
                Raise(nameof(SelectedCountText));
                Raise(nameof(CanApplyBatch));
            }
        }
    }

    public bool HasSelection => SelectedCount > 0;
    public string SelectedCountText => $"已选 {SelectedCount} 条";
    public bool CanApplyBatch => HasSelection && !string.IsNullOrEmpty(SelectedBatchPriority);

    internal void RowCheckChanged()
    {
        SelectedCount = AllRows().Count(r => r.IsChecked);
        foreach (var row in AllRows()) row.NotifyBatchCheck();
    }

    // ══ 命令 ══
    private ICommand? _openCommand;
    public ICommand OpenCommand => _openCommand ??= new RelayCommand(p =>
    {
        if (p is TodoRowViewModel r) _openDossier(r.Card);
        else if (p is CompletedRowViewModel c) _openDossier(c.Card);
    });

    private ICommand? _ringCommand;
    public ICommand RingCommand => _ringCommand ??= new RelayCommand(p =>
    {
        if (p is TodoRowViewModel r) RequestClose(r);
    });

    private ICommand? _applyBatchCommand;
    public ICommand ApplyBatchCommand => _applyBatchCommand ??= new RelayCommand(async _ => await ApplyBatchAsync());

    private ICommand? _clearSelectionCommand;
    public ICommand ClearSelectionCommand => _clearSelectionCommand ??= new RelayCommand(_ =>
    {
        foreach (var row in AllRows()) row.IsChecked = false;
    });

    private ICommand? _toggleCompletedCommand;
    public ICommand ToggleCompletedCommand => _toggleCompletedCommand ??= new RelayCommand(_ =>
    {
        IsCompletedExpanded = !IsCompletedExpanded;
        CompletedToggleText = IsCompletedExpanded ? "收起" : "展开";
    });

    // ══ 行内快捷写（F3）：四个非终态 / 优先级下拉 ══
    public async Task HandleStatusChangeAsync(TodoRowViewModel row, string value, string previous)
    {
        var canonicalStatus = ItemTypeSemantics.NormalizeStatus(value);
        if (!ItemTypeSemantics.IsEditableNonTerminalStatus(canonicalStatus))
        {
            row.RevertCombos(previous, row.Card.Model.Priority);
            AppInteraction.Current.Alert("操作失败", "DONE/CANCELLED 必须使用闭环或终止操作，不能通过普通状态下拉修改。");
            return;
        }

        try
        {
            var written = await _host.Writer.SetLifecycleStatusAsync(row.Card.Id, canonicalStatus);
            ReplaceOpen(written);
            row.ApplyWritten(written);
            _host.ShowToast($"状态已改为「{value}」");
            if (StatusFilter != All) ApplyFilters(); // 过滤态下行可能不再命中
            await _host.RefreshAfterItemWriteAsync(written);
        }
        catch (Exception ex)
        {
            row.RevertCombos(previous, row.Card.Model.Priority);
            AppInteraction.Current.Alert("操作失败", ex.Message); // Core 错误文案原样透出
        }
    }

    public async Task HandlePriorityChangeAsync(TodoRowViewModel row, string value, string previous)
    {
        try
        {
            var written = await _host.Writer.PatchAsync(
                row.Card.Id, new ItemPatch(new Dictionary<string, object?> { ["priority"] = value }));
            ReplaceOpen(written);
            row.ApplyWritten(written);
            _host.ShowToast($"优先级已改为「{value}」");
            if (PriorityFilter != All) ApplyFilters();
            await _host.RefreshAfterItemWriteAsync(written);
        }
        catch (Exception ex)
        {
            row.RevertCombos(row.Card.StatusText, previous);
            AppInteraction.Current.Alert("操作失败", ex.Message);
        }
    }

    /// <summary>CR-009 行内逐条勾选：写后重建待办行，并在最后一条完成时自动弹正常闭环框。</summary>
    internal async Task HandleChecklistStepToggleAsync(TodoRowViewModel row, ChecklistStepViewModel step)
    {
        var markingDone = !step.IsDone;
        try
        {
            var written = await _host.Writer.SetStepDoneAsync(row.Card.Id, step.Index, markingDone);
            ReplaceOpen(written);
            _expandedChecklistItemIds.Add(written.Id);
            ApplyFilters();
            _host.ShowToast(markingDone ? "已完成下一步" : "已取消勾选下一步");
            await _host.RefreshAfterItemWriteAsync(written);

            // CR-009：勾完最后一条即自动进入正常闭环，结果仍由用户填写。
            if (markingDone && NextStepList.IncompleteCount(written.NextSteps) == 0)
                AppInteraction.Current.ShowCloseItem(_host, new ItemCardViewModel(written));
        }
        catch (Exception ex)
        {
            step.RestoreVisual();
            row.SetChecklistError(ex.Message); // Core 文案原样透出
        }
    }

    internal void SetChecklistExpanded(string itemId, bool expanded)
    {
        if (expanded) _expandedChecklistItemIds.Add(itemId);
        else _expandedChecklistItemIds.Remove(itemId);
    }

    public async Task ApplyBatchAsync()
    {
        if (SelectedBatchPriority is not { } priority) return;
        var targets = AllRows().Where(r => r.IsChecked).ToList();
        var done = 0;
        var writtenItems = new List<SiteItem>();
        foreach (var row in targets)
        {
            if (row.Card.Model.Priority == priority)
            {
                row.IsChecked = false;
                continue;
            }
            try
            {
                var written = await _host.Writer.PatchAsync(
                    row.Card.Id, new ItemPatch(new Dictionary<string, object?> { ["priority"] = priority }));
                ReplaceOpen(written);
                writtenItems.Add(written);
                done++;
            }
            catch (Exception ex)
            {
                AppInteraction.Current.Alert("操作失败", ex.Message); // Core 错误文案原样透出；中止剩余
                break;
            }
        }

        if (done > 0)
        {
            _host.ShowToast($"已将 {done} 条优先级改为「{priority}」");
            ApplyFilters(); // 就地重筛刷新各行
            await _host.RefreshAfterItemWritesAsync(writtenItems);
        }
    }

    private void ReplaceOpen(SiteItem written)
    {
        var index = _open.FindIndex(i => i.Id == written.Id);
        if (index >= 0) _open[index] = written;
    }

    private IEnumerable<TodoRowViewModel> AllRows() => Groups.SelectMany(g => g.Rows);

    private void RequestClose(TodoRowViewModel row)
    {
        if (!row.Card.CanClose) return;
        // 结果框前先透出 Core 的硬拦语义；否则 CloseAsync 会先要求 result，用户看不到真正阻因。
        if (row.Card.IncompleteNextStepCount > 0)
        {
            row.ShowChecklistGuard(row.Card.IncompleteNextStepCount);
            return;
        }
        AppInteraction.Current.ShowCloseItem(_host, row.Card);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        ErrorText = "";
        try
        {
            var items = await _host.Query.GetAllAsync(cancellationToken);
            // CR-098：待办 = 任务（含日常提醒），不含现场问题。生产 18 条未闭环问题一条截止都没有，
            // 混进来只能全堆在「无时间」组——那就是用户说的"重复、意义不大"。
            // 注意只改本页过滤，ItemTypeSemantics.IsTodo 本身不动（闭环/推迟语义仍覆盖问题）。
            _open = items
                .Where(i => ItemTypeSemantics.IsTodo(i) && !ItemTypeSemantics.IsSiteIssue(i) && !ItemTypeSemantics.IsClosed(i))
                .ToList();
            OpenCount = _open.Count;
            _closed = items
                .Where(i => ItemTypeSemantics.IsTodo(i) && !ItemTypeSemantics.IsSiteIssue(i) && ItemTypeSemantics.IsClosed(i))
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
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);

        var typeKey = TypeFilter switch
        {
            "日常提醒" => ItemTypeSemantics.DailyReminder,
            "工作任务" => ItemTypeSemantics.WorkTask,
            _ => (string?)null,
        };
        var filtered = _open.Where(i =>
            (typeKey is null || ItemTypeSemantics.EffectiveCanonicalType(i) == typeKey) &&
            (StatusFilter == All || ItemTypeSemantics.StatusLabel(i) == StatusFilter) &&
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
        RowCheckChanged();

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
        return new TodoRowViewModel(
            this,
            card,
            card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
            Services.TimeText.Parse(i.RemindAt) is { } r ? $"{r.Month}-{r.Day} {r:HH:mm}" : "—",
            dueDay is { } d ? $"{d.Month}-{d.Day}" : "—",
            dueDay is { } dd && dd < today,
            dueDay == today,
            _expandedChecklistItemIds.Contains(i.Id))
        {
            RingCommand = RingCommand,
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
