using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

internal sealed class ProgressSequenceComparer : IComparer<string>
{
    public static ProgressSequenceComparer Instance { get; } = new();

    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        for (var index = 0; index < Math.Min(leftParts.Length, rightParts.Length); index++)
        {
            var leftNumeric = int.TryParse(leftParts[index], out var leftNumber);
            var rightNumeric = int.TryParse(rightParts[index], out var rightNumber);
            var comparison = leftNumeric && rightNumeric
                ? leftNumber.CompareTo(rightNumber)
                : string.Compare(leftParts[index], rightParts[index], StringComparison.OrdinalIgnoreCase);
            if (comparison != 0) return comparison;
        }
        return leftParts.Length.CompareTo(rightParts.Length);
    }
}

/// <summary>工程进度表中的单个节点；保留 Core 节点原值，并补齐只读展示口径。</summary>
public sealed class ProgressNodeRowViewModel : ViewModelBase
{
    public ProgressNodeRowViewModel(ProgressNode node, DateOnly today)
    {
        Node = node;
        NodeId = node.Id;
        Sequence = string.IsNullOrWhiteSpace(node.Sequence) ? node.Id : node.Sequence;
        Title = string.IsNullOrWhiteSpace(node.Title) ? "未命名节点" : node.Title.Trim();
        Level1 = string.IsNullOrWhiteSpace(node.Level1) ? "未分组工程" : node.Level1.Trim();
        Unit = Clean(node.Unit);
        Workface = Clean(node.Workface);
        HierarchyText = string.IsNullOrWhiteSpace(node.Hierarchy)
            ? node.IsLeaf == 1 ? "工作面" : "汇总节点"
            : node.Hierarchy.Trim();
        IsSummary = node.IsSummary == 1 || node.IsLeaf != 1;
        IsLeaf = node.IsLeaf == 1;
        IsCompleted = IsLeaf && (node.Status == "已完成" || !string.IsNullOrWhiteSpace(node.ActualFinishDate));
        PlannedStartDay = ParseDay(node.PlannedStart);
        TargetFinishDay = ParseDay(node.TargetFinish);
        IsLate = IsLeaf && !IsCompleted && TargetFinishDay is { } targetDay && targetDay < today;
        IsNotStarted = IsLeaf && !IsCompleted && !IsLate && node.Status == "未开始";
        IsActive = IsLeaf && !IsCompleted && !IsLate && !IsNotStarted;

        StatusText = IsSummary
            ? "汇总"
            : IsLate
                ? "滞后"
                : IsCompleted
                    ? "已完成"
                    : IsNotStarted
                        ? "未开始"
                        : "正常推进";
        RawStatusText = string.IsNullOrWhiteSpace(node.Status) ? "—" : node.Status.Trim();
        PlannedStartText = DisplayDay(node.PlannedStart);
        TargetFinishText = DisplayDay(node.TargetFinish);
        ActualFinishText = DisplayDay(node.ActualFinishDate);
        UpdatedAtText = DisplayMoment(node.UpdatedAt);
        LatestProgressText = EmptyAs(node.LatestProgress, "暂无进展记录");
        DelayReasonText = EmptyAs(node.DelayReason, "未记录滞后原因");
        ImpactAssessmentText = EmptyAs(node.ImpactAssessment, "未记录影响评估");
        RecoveryActionText = EmptyAs(node.RecoveryAction, "未记录追回措施");
        DelayNoteText = EmptyAs(node.DelayNote, "—");
        HasDelayDetails = IsLate || !string.IsNullOrWhiteSpace(node.DelayReason)
            || !string.IsNullOrWhiteSpace(node.ImpactAssessment)
            || !string.IsNullOrWhiteSpace(node.RecoveryAction);
        LocationText = BuildLocation(Unit, Workface);
        SearchText = string.Join('\n', new[]
        {
            NodeId, Sequence, Title, Level1, Unit, Workface, HierarchyText,
            node.Status, node.LatestProgress, node.DelayReason, node.RecoveryAction,
        }).ToUpperInvariant();

        var depth = Math.Clamp(Sequence.Count(c => c == '.'), 0, 3);
        TitleIndent = new Thickness(depth * 14, 0, 0, 0);
        LateDaysText = IsLate && TargetFinishDay is { } lateTarget
            ? $"滞后 {Math.Max(1, today.DayNumber - lateTarget.DayNumber)} 天"
            : "";
    }

    public ProgressNode Node { get; }
    public string NodeId { get; }
    public string Sequence { get; }
    public string Title { get; }
    public string Level1 { get; }
    public string Unit { get; }
    public string Workface { get; }
    public string HierarchyText { get; }
    public string LocationText { get; }
    public string StatusText { get; }
    public string RawStatusText { get; }
    public string PlannedStartText { get; }
    public string TargetFinishText { get; }
    public string ActualFinishText { get; }
    public string UpdatedAtText { get; }
    public string LatestProgressText { get; }
    public string DelayReasonText { get; }
    public string ImpactAssessmentText { get; }
    public string RecoveryActionText { get; }
    public string DelayNoteText { get; }
    public string LateDaysText { get; }
    public string SearchText { get; }
    public Thickness TitleIndent { get; }
    public bool IsSummary { get; }
    public bool IsLeaf { get; }
    public bool IsCompleted { get; }
    public bool IsLate { get; }
    public bool IsNotStarted { get; }
    public bool IsActive { get; }
    public bool HasDelayDetails { get; }
    public DateOnly? PlannedStartDay { get; }
    public DateOnly? TargetFinishDay { get; }

    private double _startFraction;
    public double StartFraction { get => _startFraction; private set => Set(ref _startFraction, value); }

    private double _durationFraction;
    public double DurationFraction { get => _durationFraction; private set => Set(ref _durationFraction, value); }

    private bool _hasSchedule;
    public bool HasSchedule { get => _hasSchedule; private set => Set(ref _hasSchedule, value); }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public bool MatchesStatus(string filter) => filter switch
    {
        "滞后" => IsLate,
        "正常推进" => IsActive,
        "未开始" => IsNotStarted,
        "已完成" => IsCompleted,
        _ => true,
    };

    public void SetTimeline(DateOnly rangeStart, DateOnly rangeEnd)
    {
        if (PlannedStartDay is not { } plannedStart || TargetFinishDay is not { } targetFinish)
        {
            HasSchedule = false;
            StartFraction = 0;
            DurationFraction = 0;
            return;
        }

        if (targetFinish < plannedStart) (plannedStart, targetFinish) = (targetFinish, plannedStart);
        var totalDays = Math.Max(1, rangeEnd.DayNumber - rangeStart.DayNumber + 1);
        var clippedStart = Math.Max(rangeStart.DayNumber, plannedStart.DayNumber);
        var clippedEnd = Math.Min(rangeEnd.DayNumber, targetFinish.DayNumber);
        HasSchedule = clippedEnd >= clippedStart;
        StartFraction = Math.Clamp((double)(clippedStart - rangeStart.DayNumber) / totalDays, 0, 1);
        DurationFraction = HasSchedule
            ? Math.Clamp((double)(clippedEnd - clippedStart + 1) / totalDays, 1d / totalDays, 1)
            : 0;
    }

    public bool IsLinkedFrom(string linkedNode)
    {
        if (string.IsNullOrWhiteSpace(linkedNode)) return false;
        var keys = linkedNode.Split([',', '，', ';', '；', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return keys.Any(key => string.Equals(key, NodeId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, Sequence, StringComparison.OrdinalIgnoreCase));
    }

    private static string Clean(string value) => value.Trim() is "" or "-" ? "" : value.Trim();

    private static string BuildLocation(string unit, string workface)
    {
        var parts = new[] { unit, workface }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
        return parts.Length == 0 ? "未标注单元与工作面" : string.Join(" · ", parts);
    }

    private static string EmptyAs(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static DateOnly? ParseDay(string value) =>
        DateOnly.TryParse(value, out var day) ? day : null;

    private static string DisplayDay(string value) => ParseDay(value) is { } day
        ? day.ToString("yyyy-MM-dd")
        : "—";

    private static string DisplayMoment(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        if (DateTimeOffset.TryParse(value, out var moment)) return moment.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return value.Length > 16 ? value[..16] : value;
    }
}

public sealed class ProgressGroupViewModel
{
    public required string Title { get; init; }
    public required IReadOnlyList<ProgressNodeRowViewModel> Nodes { get; init; }
    public string CountText => $"{Nodes.Count} 个节点";
    public string LeafCountText => $"{Nodes.Count(n => n.IsLeaf)} 个叶子节点";
}

/// <summary>R1-补遗：甘特图扁平行，用于左列标签与右列时间轴同步滚动。</summary>
public abstract class GanttRowViewModel : ViewModelBase
{
    public abstract bool IsGroupHeader { get; }
    public abstract double RowHeight { get; }
}

public sealed class GanttGroupRowViewModel(ProgressGroupViewModel group) : GanttRowViewModel
{
    public override bool IsGroupHeader => true;
    public override double RowHeight => 36;
    public string Title => group.Title;
    public string CountText => group.CountText;
    public string LeafCountText => group.LeafCountText;
}

public sealed class GanttNodeRowViewModel(ProgressNodeRowViewModel node) : GanttRowViewModel
{
    public override bool IsGroupHeader => false;
    public override double RowHeight => 52;
    public ProgressNodeRowViewModel Node => node;
}

public sealed class ProgressRelatedItemViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string MetaText { get; init; }
    public required string StatusText { get; init; }
}

public sealed class ProgressTimeTickViewModel
{
    public required string Label { get; init; }
    public required double OffsetFraction { get; init; }
    public bool IsYearStart { get; init; }
}

/// <summary>
/// 工程进度页（U7 + CR-010）：节点层级分组、筛选、可编辑详情与清空重建式年度导入。
/// </summary>
public sealed class ProgressViewModel : ViewModelBase
{
    private readonly IQueryService _query;
    private readonly IProgressNodeWriter _writer;
    private readonly IProgressImportService _importer;
    private readonly IProgressPageInteraction _interaction;
    private readonly Action<ItemCardViewModel> _openDossier;
    private readonly Func<bool> _isMultiEndpointEnabled;
    private readonly Func<string> _getPeerRole;
    private List<ProgressNodeRowViewModel> _allNodes = [];
    private IReadOnlyList<SiteItem> _allItems = [];

    private readonly RelayCommand _addNodeCommand;
    private readonly RelayCommand _editSelectedNodeCommand;
    private readonly RelayCommand _deleteSelectedNodeCommand;
    private readonly RelayCommand _importYearlyPlanCommand;

    public ProgressViewModel(
        IQueryService query,
        IProgressNodeWriter writer,
        IProgressImportService importer,
        IProgressPageInteraction interaction,
        Action<ItemCardViewModel> openDossier,
        Func<bool>? isMultiEndpointEnabled = null,
        Func<string>? getPeerRole = null)
    {
        _query = query;
        _writer = writer;
        _importer = importer;
        _interaction = interaction;
        _openDossier = openDossier;
        _isMultiEndpointEnabled = isMultiEndpointEnabled ?? (() => false);
        _getPeerRole = getPeerRole ?? (() => "");
        SelectNodeCommand = new RelayCommand(p => SelectNode(p as ProgressNodeRowViewModel));
        OpenRelatedCommand = new RelayCommand(p =>
        {
            if (p is ProgressRelatedItemViewModel related) _openDossier(related.Card);
        });
        CloseDetailCommand = new RelayCommand(_ => IsDetailOpen = false);
        ClearFiltersCommand = new RelayCommand(_ =>
        {
            _keyword = "";
            _selectedStatus = "全部状态";
            Raise(nameof(Keyword));
            Raise(nameof(SelectedStatus));
            ApplyFilter();
        });
        _addNodeCommand = new RelayCommand(async _ => await AddNodeAsync(), _ => IsIdle);
        _editSelectedNodeCommand = new RelayCommand(async _ => await EditSelectedNodeAsync(), _ => CanEditSelection);
        _deleteSelectedNodeCommand = new RelayCommand(async _ => await DeleteSelectedNodeAsync(), _ => CanEditSelection);
        _importYearlyPlanCommand = new RelayCommand(
            async _ => await ImportYearlyPlanAsync(),
            _ => IsIdle && CanImportYearlyPlan);
    }

    public IReadOnlyList<string> StatusOptions { get; } = ["全部状态", "滞后", "正常推进", "未开始", "已完成"];
    public ObservableCollection<ProgressGroupViewModel> Groups { get; } = [];
    public ObservableCollection<GanttRowViewModel> Rows { get; } = [];
    public ObservableCollection<ProgressRelatedItemViewModel> RelatedItems { get; } = [];
    public ObservableCollection<ProgressTimeTickViewModel> TimeTicks { get; } = [];

    private const double GanttTickWidth = 76;
    private const double MinTrackWidth = 640;

    private double _timelineTrackWidth;
    public double TimelineTrackWidth
    {
        get => _timelineTrackWidth;
        private set => Set(ref _timelineTrackWidth, value);
    }

    public void UpdateTimelineTrackWidth(double viewportWidth)
    {
        TimelineTrackWidth = Math.Max(viewportWidth, TimeTicks.Count * GanttTickWidth);
    }

    public ICommand SelectNodeCommand { get; }
    public ICommand OpenRelatedCommand { get; }
    public ICommand CloseDetailCommand { get; }
    public ICommand ClearFiltersCommand { get; }
    public ICommand AddNodeCommand => _addNodeCommand;
    public ICommand EditSelectedNodeCommand => _editSelectedNodeCommand;
    public ICommand DeleteSelectedNodeCommand => _deleteSelectedNodeCommand;
    public ICommand ImportYearlyPlanCommand => _importYearlyPlanCommand;

    private string _keyword = "";
    public string Keyword
    {
        get => _keyword;
        set
        {
            if (Set(ref _keyword, value)) ApplyFilter();
        }
    }

    private string _selectedStatus = "全部状态";
    public string SelectedStatus
    {
        get => _selectedStatus;
        set
        {
            if (Set(ref _selectedStatus, value)) ApplyFilter();
        }
    }

    private string _totalCountText = "0";
    public string TotalCountText { get => _totalCountText; private set => Set(ref _totalCountText, value); }

    private string _leafCountText = "0";
    public string LeafCountText { get => _leafCountText; private set => Set(ref _leafCountText, value); }

    private string _completedCountText = "0";
    public string CompletedCountText { get => _completedCountText; private set => Set(ref _completedCountText, value); }

    private string _activeCountText = "0";
    public string ActiveCountText { get => _activeCountText; private set => Set(ref _activeCountText, value); }

    private string _notStartedCountText = "0";
    public string NotStartedCountText { get => _notStartedCountText; private set => Set(ref _notStartedCountText, value); }

    private string _lateCountText = "0";
    public string LateCountText { get => _lateCountText; private set => Set(ref _lateCountText, value); }

    private string _completionRateText = "0%";
    public string CompletionRateText { get => _completionRateText; private set => Set(ref _completionRateText, value); }

    private double _completionFraction;
    public double CompletionFraction { get => _completionFraction; private set => Set(ref _completionFraction, value); }

    private string _visibleCountText = "显示 0 / 0";
    public string VisibleCountText { get => _visibleCountText; private set => Set(ref _visibleCountText, value); }

    private bool _hasRows;
    public bool HasRows { get => _hasRows; private set => Set(ref _hasRows, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set => Set(ref _errorText, value); }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            Raise(nameof(IsIdle));
            Raise(nameof(CanEditSelection));
            RaiseCommandStates();
        }
    }

    public bool IsIdle => !IsBusy;
    public bool CanEditSelection => !IsBusy && SelectedNode is not null;
    public bool CanImportYearlyPlan =>
        !_isMultiEndpointEnabled()
        || string.Equals(_getPeerRole(), "primary", StringComparison.OrdinalIgnoreCase);
    public string ImportYearlyPlanHint =>
        CanImportYearlyPlan ? "" : "年度导入只在主机执行";

    public void RefreshImportPermission()
    {
        Raise(nameof(CanImportYearlyPlan));
        Raise(nameof(ImportYearlyPlanHint));
        _importYearlyPlanCommand.RaiseCanExecuteChanged();
    }

    private string _timelineRangeText = "";
    public string TimelineRangeText { get => _timelineRangeText; private set => Set(ref _timelineRangeText, value); }

    private double _todayFraction;
    public double TodayFraction { get => _todayFraction; private set => Set(ref _todayFraction, value); }

    private bool _showTodayLine;
    public bool ShowTodayLine { get => _showTodayLine; private set => Set(ref _showTodayLine, value); }

    private bool _isDetailOpen;
    public bool IsDetailOpen { get => _isDetailOpen; private set => Set(ref _isDetailOpen, value); }

    private ProgressNodeRowViewModel? _selectedNode;
    public ProgressNodeRowViewModel? SelectedNode
    {
        get => _selectedNode;
        private set
        {
            if (!Set(ref _selectedNode, value)) return;
            Raise(nameof(HasSelection));
            Raise(nameof(CanEditSelection));
            RaiseCommandStates();
        }
    }
    public bool HasSelection => SelectedNode is not null;

    private string _relatedCountText = "0 条";
    public string RelatedCountText { get => _relatedCountText; private set => Set(ref _relatedCountText, value); }

    private bool _hasRelatedItems;
    public bool HasRelatedItems { get => _hasRelatedItems; private set => Set(ref _hasRelatedItems, value); }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync(null, openDetail: false, cancellationToken);
    }

    public async Task AddNodeAsync()
    {
        if (IsBusy) return;
        ErrorText = "";
        try
        {
            if (_interaction.ShowNodeEditor(_writer, null))
                await LoadAsync(null, openDetail: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorText = $"新增工程节点失败：{ex.Message}";
        }
    }

    public async Task EditSelectedNodeAsync()
    {
        if (!CanEditSelection || SelectedNode is null) return;
        var selected = SelectedNode.Node;
        ErrorText = "";
        try
        {
            if (_interaction.ShowNodeEditor(_writer, selected))
                await LoadAsync(selected.Id, openDetail: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorText = $"编辑工程节点失败：{ex.Message}";
        }
    }

    public async Task DeleteSelectedNodeAsync()
    {
        if (!CanEditSelection || SelectedNode is null) return;
        var selected = SelectedNode.Node;
        try
        {
            if (!_interaction.ConfirmDelete(selected)) return;
        }
        catch (Exception ex)
        {
            ErrorText = $"打开删除确认失败：{ex.Message}";
            return;
        }

        await RunBusyAsync(async () =>
        {
            await _writer.DeleteNodeAsync(selected.Id);
            await LoadAsync(null, openDetail: false, CancellationToken.None);
        }, "删除工程节点失败");
    }

    public async Task ImportYearlyPlanAsync()
    {
        if (IsBusy) return;
        if (!CanImportYearlyPlan)
        {
            ErrorText = "年度导入只在主机执行";
            return;
        }

        ErrorText = "";
        int existingNodeCount;
        try
        {
            existingNodeCount = (await _query.GetProgressNodesAsync(CancellationToken.None)).Count;
            if (!_interaction.ConfirmYearlyPlanReplace(existingNodeCount)) return;
        }
        catch (Exception ex)
        {
            ErrorText = $"打开年度导入确认失败：{ex.Message}";
            return;
        }

        string? jsonPath;
        try
        {
            jsonPath = _interaction.PickYearlyPlanJson();
        }
        catch (Exception ex)
        {
            ErrorText = $"选择年度计划失败：{ex.Message}";
            return;
        }
        if (string.IsNullOrWhiteSpace(jsonPath)) return;

        ProgressImportResult? result = null;
        await RunBusyAsync(async () =>
        {
            result = await _importer.ImportYearlyPlanAsync(jsonPath);
            await LoadAsync(null, openDetail: false, CancellationToken.None);
        }, "导入年度计划失败");
        if (result is not null)
        {
            try
            {
                _interaction.ShowImportResult(result);
            }
            catch (Exception ex)
            {
                ErrorText = $"年度计划已导入，但结果弹窗打开失败：{ex.Message}";
            }
        }
    }

    private async Task LoadAsync(
        string? selectedNodeId,
        bool openDetail,
        CancellationToken cancellationToken)
    {
        ErrorText = "";
        try
        {
            var nodes = await _query.GetProgressNodesAsync(cancellationToken);
            _allItems = await _query.GetAllAsync(cancellationToken);
            var today = DateOnly.FromDateTime(DateTime.Today);
            _allNodes = nodes
                .Select(node => new ProgressNodeRowViewModel(node, today))
                .OrderBy(node => node.Sequence, ProgressSequenceComparer.Instance)
                .ToList();
            BuildTimeline(today);
            BuildSummary();
            SelectNode(null, openDetail: false);
            ApplyFilter();
            if (!string.IsNullOrWhiteSpace(selectedNodeId))
            {
                var restored = _allNodes.FirstOrDefault(node => node.NodeId == selectedNodeId);
                if (restored is not null)
                    SelectNode(restored, openDetail);
            }
        }
        catch (Exception ex)
        {
            ErrorText = $"工程进度读取失败：{ex.Message}";
            _allNodes = [];
            Groups.Clear();
            Rows.Clear();
            HasRows = false;
            SelectNode(null, openDetail: false);
        }
    }

    private async Task RunBusyAsync(Func<Task> action, string failurePrefix)
    {
        if (IsBusy) return;
        ErrorText = "";
        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ErrorText = $"{failurePrefix}：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RaiseCommandStates()
    {
        _addNodeCommand?.RaiseCanExecuteChanged();
        _editSelectedNodeCommand?.RaiseCanExecuteChanged();
        _deleteSelectedNodeCommand?.RaiseCanExecuteChanged();
        _importYearlyPlanCommand?.RaiseCanExecuteChanged();
    }

    private void BuildTimeline(DateOnly today)
    {
        var scheduledDays = _allNodes
            .SelectMany(node => new[] { node.PlannedStartDay, node.TargetFinishDay })
            .Where(day => day.HasValue)
            .Select(day => day!.Value)
            .ToList();
        var minimum = scheduledDays.Count > 0 ? scheduledDays.Min() : new DateOnly(today.Year, 1, 1);
        var maximum = scheduledDays.Count > 0 ? scheduledDays.Max() : new DateOnly(today.Year, 12, 31);
        var rangeStart = new DateOnly(minimum.Year, minimum.Month, 1);
        var rangeEnd = new DateOnly(maximum.Year, maximum.Month, DateTime.DaysInMonth(maximum.Year, maximum.Month));
        var totalDays = Math.Max(1, rangeEnd.DayNumber - rangeStart.DayNumber + 1);

        foreach (var node in _allNodes) node.SetTimeline(rangeStart, rangeEnd);

        TimeTicks.Clear();
        for (var month = rangeStart; month <= rangeEnd; month = month.AddMonths(1))
        {
            TimeTicks.Add(new ProgressTimeTickViewModel
            {
                Label = month.Month == 1 ? $"{month.Year}年1月" : $"{month.Month}月",
                OffsetFraction = (double)(month.DayNumber - rangeStart.DayNumber) / totalDays,
                IsYearStart = month.Month == 1,
            });
        }

        TimelineRangeText = rangeStart.Year == rangeEnd.Year
            ? $"{rangeStart.Year}年{rangeStart.Month}月—{rangeEnd.Month}月"
            : $"{rangeStart.Year}年{rangeStart.Month}月—{rangeEnd.Year}年{rangeEnd.Month}月";
        ShowTodayLine = today >= rangeStart && today <= rangeEnd;
        TodayFraction = ShowTodayLine
            ? Math.Clamp((double)(today.DayNumber - rangeStart.DayNumber) / totalDays, 0, 1)
            : 0;
        TimelineTrackWidth = Math.Max(MinTrackWidth, TimeTicks.Count * GanttTickWidth);
    }

    private void BuildSummary()
    {
        var leaves = _allNodes.Where(node => node.IsLeaf).ToList();
        var completed = leaves.Count(node => node.IsCompleted);
        TotalCountText = _allNodes.Count.ToString();
        LeafCountText = leaves.Count.ToString();
        CompletedCountText = completed.ToString();
        ActiveCountText = leaves.Count(node => node.IsActive).ToString();
        NotStartedCountText = leaves.Count(node => node.IsNotStarted).ToString();
        LateCountText = leaves.Count(node => node.IsLate).ToString();
        CompletionFraction = leaves.Count == 0 ? 0 : (double)completed / leaves.Count;
        CompletionRateText = $"{Math.Round(CompletionFraction * 100)}%";
    }

    private void ApplyFilter()
    {
        if (_allNodes.Count == 0)
        {
            Groups.Clear();
            Rows.Clear();
            HasRows = false;
            VisibleCountText = "显示 0 / 0";
            SelectNode(null, openDetail: false);
            return;
        }

        var keyword = Keyword.Trim().ToUpperInvariant();
        var filtered = _allNodes
            .Where(node => node.MatchesStatus(SelectedStatus))
            .Where(node => keyword.Length == 0 || node.SearchText.Contains(keyword, StringComparison.Ordinal))
            .ToList();

        Groups.Clear();
        Rows.Clear();
        foreach (var group in filtered.GroupBy(node => node.Level1))
        {
            var rows = group.ToList();
            var groupVm = new ProgressGroupViewModel { Title = group.Key, Nodes = rows };
            Groups.Add(groupVm);
            Rows.Add(new GanttGroupRowViewModel(groupVm));
            foreach (var node in rows)
                Rows.Add(new GanttNodeRowViewModel(node));
        }

        HasRows = filtered.Count > 0;
        VisibleCountText = $"显示 {filtered.Count} / {_allNodes.Count}";
        if (SelectedNode is not null && !filtered.Contains(SelectedNode))
            SelectNode(null, openDetail: false);
    }

    private void SelectNode(ProgressNodeRowViewModel? node, bool openDetail = true)
    {
        if (ReferenceEquals(SelectedNode, node))
        {
            IsDetailOpen = openDetail && node is not null;
            return;
        }
        if (SelectedNode is not null) SelectedNode.IsSelected = false;
        SelectedNode = node;
        if (SelectedNode is not null) SelectedNode.IsSelected = true;
        BuildRelatedItems();
        IsDetailOpen = openDetail && node is not null;
    }

    private void BuildRelatedItems()
    {
        RelatedItems.Clear();
        if (SelectedNode is null)
        {
            RelatedCountText = "0 条";
            HasRelatedItems = false;
            return;
        }

        foreach (var item in _allItems.Where(item => SelectedNode.IsLinkedFrom(item.LinkedNode)))
        {
            var card = new ItemCardViewModel(item);
            RelatedItems.Add(new ProgressRelatedItemViewModel
            {
                Card = card,
                Title = FirstLine(item.Text),
                MetaText = string.IsNullOrWhiteSpace(item.SiteArea)
                    ? card.TypeLabel
                    : $"{card.TypeLabel} · {item.SiteArea}",
                StatusText = card.StatusText,
            });
        }

        RelatedCountText = $"{RelatedItems.Count} 条";
        HasRelatedItems = RelatedItems.Count > 0;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未命名事项";
        return text.Replace("\r\n", "\n").Split('\n', 2)[0].Trim();
    }
}
