using System.Collections.ObjectModel;
using System.Windows.Input;
using SiteWindows.App.Services;

namespace SiteWindows.App.ViewModels;

/// <summary>一天的分节：节头「8月8日·周五」，今天显「今天」（U3）。</summary>
public sealed class DaySectionViewModel : ViewModelBase
{
    public required DateOnly Date { get; init; }
    public required string Header { get; init; }
    public required IReadOnlyList<ItemCardViewModel> Items { get; init; }
    public int Count => Items.Count;
    public string CountText => $"{Count} 条";

    private string _dailyLogText = "";
    public string DailyLogText
    {
        get => _dailyLogText;
        set => Set(ref _dailyLogText, value);
    }

    private bool _hasDailyLog;
    public bool HasDailyLog
    {
        get => _hasDailyLog;
        set => Set(ref _hasDailyLog, value);
    }

    private bool _isDailyLogExpanded;
    public bool IsDailyLogExpanded
    {
        get => _isDailyLogExpanded;
        set => Set(ref _isDailyLogExpanded, value);
    }

    public bool IsDailyLogLoaded { get; set; }
}

public enum TimeStreamViewMode
{
    Calendar,
    List,
}

/// <summary>
/// 记录页（R1）：月历默认视图 + 列表第二视图。
/// 数据经 Core 只读接口一次取全量，筛选在内存进行。
/// 完成圈 /「转为待办」按钮（F3）：分别弹闭环弹窗与转换弹窗，写路径经 IWriteHost。
/// </summary>
public sealed class TimeStreamViewModel : ViewModelBase
{
    private const string All = "全部";

    private readonly IWriteHost _host;
    private readonly Action<ItemCardViewModel> _openDossier;
    private List<ItemCardViewModel> _all = [];
    private bool _loaded;

    public TimeStreamViewModel(
        IWriteHost host,
        Action<ItemCardViewModel> openDossier,
        Func<string?>? initialDayProvider = null)
    {
        _host = host;
        _openDossier = openDossier;
        Calendar = new CalendarViewModel(_host.Query, _openDossier, OnDaySelected, initialDayProvider);
    }

    public CalendarViewModel Calendar { get; }

    public ObservableCollection<DaySectionViewModel> Sections { get; } = [];

    // CR-098 追加（用户 08-17 目验）：类型选项改为按**实际数据**生成，与卡片上显示的类型对齐。
    // 原来写死 5 项词表而生产只有 3 种类型；且「现场事实」与「工作记录」都投影成 note，
    // 在下拉里看着就是重复项、选了还筛不出东西。类别/标签本来就是按数据生成的，这里对齐做法。
    public ObservableCollection<string> TypeOptions { get; } = [All];
    public ObservableCollection<string> CategoryOptions { get; } = [All];
    public ObservableCollection<string> TagOptions { get; } = [All];

    private TimeStreamViewMode _viewMode = TimeStreamViewMode.Calendar;
    public TimeStreamViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (Set(ref _viewMode, value))
            {
                Raise(nameof(IsCalendarMode));
                Raise(nameof(IsListMode));
            }
        }
    }

    public bool IsCalendarMode
    {
        get => ViewMode == TimeStreamViewMode.Calendar;
        set { if (value) ViewMode = TimeStreamViewMode.Calendar; }
    }

    public bool IsListMode
    {
        get => ViewMode == TimeStreamViewMode.List;
        set { if (value) ViewMode = TimeStreamViewMode.List; }
    }

    private string _typeFilter = All;
    public string TypeFilter
    {
        get => _typeFilter;
        set { if (Set(ref _typeFilter, value)) ApplyFilters(); }
    }

    private string _categoryFilter = All;
    public string CategoryFilter
    {
        get => _categoryFilter;
        set { if (Set(ref _categoryFilter, value)) ApplyFilters(); }
    }

    private string _tagFilter = All;
    public string TagFilter
    {
        get => _tagFilter;
        set { if (Set(ref _tagFilter, value)) ApplyFilters(); }
    }

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value)) ApplyFilters(); }
    }

    private string _summaryText = "";
    public string SummaryText
    {
        get => _summaryText;
        private set => Set(ref _summaryText, value);
    }

    private bool _isEmpty = true;
    public bool IsEmpty
    {
        get => _isEmpty;
        private set => Set(ref _isEmpty, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    /// <summary>月历点击后要求列表滚动定位的目标日期。</summary>
    public DateOnly? ScrollTargetDay { get; private set; }

    /// <summary>通知 View 执行滚动定位。</summary>
    public event Action? ScrollTargetRequested;

    private ICommand? _openCommand;
    public ICommand OpenCommand => _openCommand ??= new RelayCommand(p =>
    {
        if (p is ItemCardViewModel card) _openDossier(card);
    });

    private ICommand? _ringCommand;
    public ICommand RingCommand => _ringCommand ??= new RelayCommand(
        async p =>
        {
            if (p is not ItemCardViewModel card) return;
            if (!card.CanClose) return;
            if (card.IncompleteNextStepCount > 0)
            {
                await _host.OpenDossierWithChecklistGuardAsync(card, card.IncompleteNextStepCount);
                return;
            }
            AppInteraction.Current.ShowCloseItem(_host, card);
        },
        onError: exception => _host.ShowToast($"打开卷宗失败：{exception.Message}"));

    private ICommand? _promoteCommand;
    public ICommand PromoteCommand => _promoteCommand ??= new RelayCommand(p =>
    {
        if (p is ItemCardViewModel card && card.CanPromote)
            AppInteraction.Current.ShowPromoteItem(_host, card);
    });

    private ICommand? _toggleDailyLogCommand;
    public ICommand ToggleDailyLogCommand => _toggleDailyLogCommand ??= new RelayCommand(async p =>
    {
        if (p is not DaySectionViewModel section) return;
        if (!section.IsDailyLogLoaded)
        {
            try
            {
                var log = await _host.Query.GetByDateAsync(section.Date);
                section.HasDailyLog = log is not null;
                section.DailyLogText = log is null ? "当天无日报记录" : CalendarViewModel.RenderDailyLog(log);
                section.IsDailyLogLoaded = true;
            }
            catch (Exception ex)
            {
                section.HasDailyLog = false;
                section.DailyLogText = $"日报读取失败：{ex.Message}";
                section.IsDailyLogLoaded = true;
            }
        }
        if (section.HasDailyLog)
            section.IsDailyLogExpanded = !section.IsDailyLogExpanded;
    });

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        ErrorText = "";
        try
        {
            var items = await _host.Query.GetAllAsync(cancellationToken);
            _all = items.Select(i => new ItemCardViewModel(i)).ToList();
            foreach (var card in _all)
            {
                card.OpenCommand = OpenCommand;
                card.RingCommand = RingCommand;
                card.PromoteCommand = PromoteCommand;
            }

            FillTypeOptions();
            FillOptions(CategoryOptions, _all.Select(c => c.Model.Category),
                CategoryFilter, value => CategoryFilter = value);
            FillOptions(TagOptions, _all.SelectMany(c => c.Tags),
                TagFilter, value => TagFilter = value);
            _loaded = true;
            _dailyLogCache.Clear();
            ApplyFilters();
            await Calendar.InitializeAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"事项读取失败：{ex.Message}";
            IsEmpty = true;
        }
    }

    /// <summary>类型按词表顺序出（不按字典序），只留数据里真出现过的。</summary>
    private void FillTypeOptions()
    {
        var present = _all.Select(c => c.CanonicalType).ToHashSet(StringComparer.Ordinal);
        TypeOptions.Clear();
        TypeOptions.Add(All);
        foreach (var choice in ItemTypeSemantics.TypeChoices)
        {
            if (present.Contains(choice.CanonicalType)) TypeOptions.Add(choice.Label);
        }
        if (!TypeOptions.Contains(TypeFilter)) TypeFilter = All;
    }

    /// <summary>
    /// 用户 08-17 目验「筛选项有重复」的根因就在这里：原实现**只追加不清空**，
    /// 每次 LoadAsync（同步下行、写入后刷新都会调）就把全部选项再追加一遍，
    /// 于是「安全 | 待确认 | 质量 | 进度」变成两份、三份……先清再填，并保住「全部」与当前选中值。
    /// </summary>
    private static void FillOptions(
        ObservableCollection<string> target,
        IEnumerable<string> values,
        string current,
        Action<string> resetFilter)
    {
        var distinct = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();

        target.Clear();
        target.Add(All);
        foreach (var v in distinct) target.Add(v);
        if (!target.Contains(current)) resetFilter(All);
    }

    private void ApplyFilters()
    {
        if (!_loaded) return;

        var typeKey = TypeFilter == All
            ? null
            : ItemTypeSemantics.TypeChoices
                .FirstOrDefault(choice => choice.Label == TypeFilter)
                ?.CanonicalType;
        var search = SearchText.Trim();

        var filtered = _all.Where(c =>
            (typeKey is null || c.CanonicalType == typeKey) &&
            (CategoryFilter == All || c.Model.Category == CategoryFilter) &&
              (TagFilter == All || c.Tags.Contains(TagFilter)) &&
              (search.Length == 0 ||
              c.Text.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              c.Model.NextAction.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              c.NextSteps.Any(step => step.Text.Contains(search, StringComparison.OrdinalIgnoreCase))));

        var sections = filtered
            .Where(c => c.CreatedDay is not null)
            .GroupBy(c => c.CreatedDay!.Value)
            .OrderByDescending(g => g.Key)
            .Select(g => new DaySectionViewModel
            {
                Date = g.Key,
                Header = Services.TimeText.SectionHeader(g.Key),
                Items = g.ToList(),
            })
            .ToList();

        Sections.Clear();
        foreach (var s in sections)
        {
            Sections.Add(s);
        }

        ScheduleDailyLogProbe(sections);

        var shown = sections.Sum(s => s.Count);
        SummaryText = shown == _all.Count ? $"共 {_all.Count} 条" : $"筛选出 {shown} / {_all.Count} 条";
        IsEmpty = shown == 0;
    }

    // O1：日报预探测原为每次按键对每个节头各发一条查询（50 节 × N 键）。
    // 改为 ~300ms 防抖 + 取消令牌 + 按日期结果缓存；已探测过的日期不再重复查询。
    private readonly Dictionary<DateOnly, DailyLogPresence> _dailyLogCache = new();
    private CancellationTokenSource? _dailyLogProbeCts;

    private void ScheduleDailyLogProbe(IReadOnlyList<DaySectionViewModel> sections)
    {
        _dailyLogProbeCts?.Cancel();
        _dailyLogProbeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _dailyLogProbeCts = cts;
        _ = ProbeDailyLogsAsync(sections, cts.Token);
    }

    private async Task ProbeDailyLogsAsync(IReadOnlyList<DaySectionViewModel> sections, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken);
            foreach (var section in sections)
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (_dailyLogCache.TryGetValue(section.Date, out var cached))
                {
                    if (cached.HasLog)
                    {
                        section.DailyLogText = cached.Text;
                        section.HasDailyLog = true;
                    }
                    continue;
                }

                var log = await _host.Query.GetByDateAsync(section.Date, cancellationToken);
                var presence = new DailyLogPresence(
                    log is not null,
                    log is null ? "" : CalendarViewModel.RenderDailyLog(log));
                _dailyLogCache[section.Date] = presence;
                if (presence.HasLog)
                {
                    section.DailyLogText = presence.Text;
                    section.HasDailyLog = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 新一次按键/筛选取消了本轮探测。
        }
        catch
        {
            // 日报预探测失败不影响列表主展示。
        }
    }

    private sealed record DailyLogPresence(bool HasLog, string Text);

    private void OnDaySelected(DateOnly day)
    {
        ViewMode = TimeStreamViewMode.List;
        ApplyFilters();

        var target = FindNearestDay(day);
        if (target != day)
            _host.ShowToast("该天无记录，已定位到最近一天");

        ScrollTargetDay = target;
        ScrollTargetRequested?.Invoke();
    }

    private DateOnly FindNearestDay(DateOnly day)
    {
        foreach (var section in Sections)
        {
            if (section.Date <= day)
                return section.Date;
        }
        return Sections.FirstOrDefault()?.Date ?? day;
    }
}
