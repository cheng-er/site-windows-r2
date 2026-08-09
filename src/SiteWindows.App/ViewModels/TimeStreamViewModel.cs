using System.Collections.ObjectModel;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.App.Views.Dialogs;

namespace SiteWindows.App.ViewModels;

/// <summary>一天的分节：节头「8月8日·周五」，今天显「今天」（U3）。</summary>
public sealed class DaySectionViewModel
{
    public required string Header { get; init; }
    public required IReadOnlyList<ItemCardViewModel> Items { get; init; }
    public int Count => Items.Count;
    public string CountText => $"{Count} 条";
}

/// <summary>
/// 时间流页（U3）：按天分节倒序卡片流 + 筛选行（类型/类别/部位/标签/搜索）。
/// 数据经 Core 只读接口一次取全量，筛选在内存进行。
/// 完成圈 / 升格按钮（F3）：分别弹闭环弹窗与升格弹窗，写路径经 IWriteHost。
/// </summary>
public sealed class TimeStreamViewModel : ViewModelBase
{
    private const string All = "全部";

    private readonly IWriteHost _host;
    private readonly Action<ItemCardViewModel> _openDossier;
    private List<ItemCardViewModel> _all = [];
    private bool _loaded;

    public TimeStreamViewModel(IWriteHost host, Action<ItemCardViewModel> openDossier)
    {
        _host = host;
        _openDossier = openDossier;
    }

    public ObservableCollection<DaySectionViewModel> Sections { get; } = [];

    public ObservableCollection<string> TypeOptions { get; } = [All, "问题", "任务", "随手记"];
    public ObservableCollection<string> CategoryOptions { get; } = [All];
    public ObservableCollection<string> AreaOptions { get; } = [All];
    public ObservableCollection<string> TagOptions { get; } = [All];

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

    private string _areaFilter = All;
    public string AreaFilter
    {
        get => _areaFilter;
        set { if (Set(ref _areaFilter, value)) ApplyFilters(); }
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

    private ICommand? _openCommand;
    public ICommand OpenCommand => _openCommand ??= new RelayCommand(p =>
    {
        if (p is ItemCardViewModel card) _openDossier(card);
    });

    private ICommand? _ringCommand;
    public ICommand RingCommand => _ringCommand ??= new RelayCommand(async p =>
    {
        if (p is not ItemCardViewModel card) return;
        if (card.IncompleteNextStepCount > 0)
        {
            await _host.OpenDossierWithChecklistGuardAsync(card, card.IncompleteNextStepCount);
            return;
        }
        CloseItemDialog.Show(_host, card);
    });

    private ICommand? _promoteCommand;
    public ICommand PromoteCommand => _promoteCommand ??= new RelayCommand(p =>
    {
        if (p is ItemCardViewModel card) PromoteDialog.Show(_host, card);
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

            FillOptions(CategoryOptions, _all.Select(c => c.Model.Category));
            FillOptions(AreaOptions, _all.Select(c => c.Model.SiteArea));
            FillOptions(TagOptions, _all.SelectMany(c => c.Tags));
            _loaded = true;
            ApplyFilters();
        }
        catch (Exception ex)
        {
            ErrorText = $"事项读取失败：{ex.Message}";
            IsEmpty = true;
        }
    }

    private static void FillOptions(ObservableCollection<string> target, IEnumerable<string> values)
    {
        var distinct = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal);
        foreach (var v in distinct) target.Add(v);
    }

    private void ApplyFilters()
    {
        if (!_loaded) return;

        var typeKey = TypeFilter switch
        {
            "问题" => "issue",
            "任务" => "task",
            "随手记" => "note",
            _ => null,
        };
        var search = SearchText.Trim();

        var filtered = _all.Where(c =>
            (typeKey is null || c.Model.ItemType == typeKey) &&
            (CategoryFilter == All || c.Model.Category == CategoryFilter) &&
            (AreaFilter == All || c.Model.SiteArea == AreaFilter) &&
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
                Header = Services.TimeText.SectionHeader(g.Key),
                Items = g.ToList(),
            })
            .ToList();

        Sections.Clear();
        foreach (var s in sections) Sections.Add(s);

        var shown = sections.Sum(s => s.Count);
        SummaryText = shown == _all.Count ? $"共 {_all.Count} 条" : $"筛选出 {shown} / {_all.Count} 条";
        IsEmpty = shown == 0;
    }
}
