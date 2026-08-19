using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>未闭环问题墙卡片：部位/严重度/发现天数/复查时间（due_at 语义），复查超期红标。</summary>
public sealed class IssueWallCardViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string SiteAreaText { get; init; }
    public required string SeverityText { get; init; }
    public required Brush SeverityBrush { get; init; }
    /// <summary>发现天数 = 今天 − created_at。</summary>
    public required string FoundDaysText { get; init; }
    /// <summary>复查时间（due_at）；空显「复查 —」。</summary>
    public required string DueText { get; init; }
    /// <summary>复查超期（due &lt; 今天且未闭环）红标。</summary>
    public bool IsDueLate { get; init; }
    public ICommand? OpenCommand { get; set; }
    public ICommand? RingCommand { get; set; }
}

/// <summary>问题墙四列之一（安全/质量/进度/协调，固定顺序固定色）。</summary>
public sealed class IssueColumnViewModel
{
    public required string Title { get; init; }
    public required Brush TitleBrush { get; init; }
    public required IReadOnlyList<IssueWallCardViewModel> Cards { get; init; }
    public int Count => Cards.Count;
    public string CountText => $"{Count}";
}

/// <summary>趋势图一个月柱。</summary>
public sealed class TrendBarViewModel
{
    public required string Label { get; init; }
    public required string CountText { get; init; }
    public required double Fraction { get; init; }
    public required Brush BarBrush { get; init; }
}

/// <summary>超期未闭环红榜行。</summary>
public sealed class OverdueRowViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string MetaText { get; init; }
    public required string OverdueDaysText { get; init; }
    public ICommand? OpenCommand { get; set; }
}

/// <summary>已闭环档案行：整改照片缩略 + result，可搜索。</summary>
public sealed class ClosedIssueRowViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string MetaText { get; init; }
    public required string ResultText { get; init; }
    public bool HasResult => ResultText.Length > 0;
    public required IReadOnlyList<PhotoViewModel> RectifyPhotos { get; init; }
    public bool HasRectifyPhotos => RectifyPhotos.Count > 0;
    public ICommand? OpenCommand { get; set; }
}

/// <summary>
/// 问题库（U5）：上半未闭环问题墙四列 + 下半统计面板（全部内存计算，原生形状绘制，
/// 每图带图例与「切表格」）+ 已闭环档案（可搜索）+ AI / 规则降级一句判读。
/// </summary>
public sealed class IssuesViewModel : ViewModelBase
{
    // CR-099（设计\98，契约 v2）：泳道回到**四类** 安全 / 质量 / 进度 / 协调，用全 App 唯一词表。
    // CR-098 曾按"进度 0、协调 1"收成两类——判错了：用户的结构就是四分法，两端契约也定死四类。
    // 空泳道不显示（Build 里按计数过滤），四类之外的历史值仍进「其他」并在卡片上保留原类别。
    private static readonly IReadOnlyList<string> CategoryOrder = ItemTypeSemantics.IssueCategories;
    private static readonly string[] SeverityOrder = ["一般", "较大", "重大"];

    private readonly IWriteHost _host;
    private readonly Action<ItemCardViewModel> _openDossier;
    private List<SiteItem> _closedIssues = [];

    public IssuesViewModel(IWriteHost host, Action<ItemCardViewModel> openDossier)
    {
        _host = host;
        _openDossier = openDossier;
    }

    // ══ 上半：未闭环问题墙 ══
    public ObservableCollection<IssueColumnViewModel> Columns { get; } = [];

    private bool _wallEmpty = true;
    public bool WallEmpty
    {
        get => _wallEmpty;
        private set => Set(ref _wallEmpty, value);
    }

    // ══ 下半：统计面板 ══
    private string _aiVerdictText = "正在生成一句判读…";
    public string AiVerdictText { get => _aiVerdictText; private set => Set(ref _aiVerdictText, value); }

    public ObservableCollection<BarRowViewModel> MonthCategoryRows { get; } = [];
    public ObservableCollection<LegendItemViewModel> MonthCategoryLegend { get; } = [];
    private string _monthCategoryTitle = "";
    public string MonthCategoryTitle
    {
        get => _monthCategoryTitle;
        private set => Set(ref _monthCategoryTitle, value);
    }

    public ObservableCollection<BarRowViewModel> SeverityRows { get; } = [];
    public ObservableCollection<LegendItemViewModel> SeverityLegend { get; } = [];

    public ObservableCollection<BarRowViewModel> TopAreaRows { get; } = [];

    public ObservableCollection<TrendBarViewModel> TrendRows { get; } = [];
    private string _trendLegend = "";
    public string TrendLegend
    {
        get => _trendLegend;
        private set => Set(ref _trendLegend, value);
    }

    private string _avgCloseDaysText = "";
    public string AvgCloseDaysText
    {
        get => _avgCloseDaysText;
        private set => Set(ref _avgCloseDaysText, value);
    }

    private string _avgCloseSubText = "";
    public string AvgCloseSubText
    {
        get => _avgCloseSubText;
        private set => Set(ref _avgCloseSubText, value);
    }

    public ObservableCollection<OverdueRowViewModel> OverdueRows { get; } = [];

    private int _openCount;
    /// <summary>CR-098：事项页左栏「问题 N」用的未闭环计数。</summary>
    public int OpenCount
    {
        get => _openCount;
        private set => Set(ref _openCount, value);
    }

    private string _overdueCountText = "";
    public string OverdueCountText
    {
        get => _overdueCountText;
        private set => Set(ref _overdueCountText, value);
    }

    // 切表格（每图一个开关：图形 ↔ 原始数）
    private bool _monthCategoryTable;
    public bool MonthCategoryTable
    {
        get => _monthCategoryTable;
        set => Set(ref _monthCategoryTable, value);
    }

    private bool _severityTable;
    public bool SeverityTable
    {
        get => _severityTable;
        set => Set(ref _severityTable, value);
    }

    private bool _topAreaTable;
    public bool TopAreaTable
    {
        get => _topAreaTable;
        set => Set(ref _topAreaTable, value);
    }

    private bool _trendTable;
    public bool TrendTable
    {
        get => _trendTable;
        set => Set(ref _trendTable, value);
    }

    // ══ 已闭环档案 ══
    public ObservableCollection<ClosedIssueRowViewModel> ClosedRows { get; } = [];

    private string _archiveSearch = "";
    public string ArchiveSearch
    {
        get => _archiveSearch;
        set { if (Set(ref _archiveSearch, value)) ApplyArchiveFilter(); }
    }

    private string _archiveCountText = "";
    public string ArchiveCountText
    {
        get => _archiveCountText;
        private set => Set(ref _archiveCountText, value);
    }

    private bool _archiveEmpty = true;
    public bool ArchiveEmpty
    {
        get => _archiveEmpty;
        private set => Set(ref _archiveEmpty, value);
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
        if (p is IssueWallCardViewModel w) _openDossier(w.Card);
        else if (p is OverdueRowViewModel o) _openDossier(o.Card);
        else if (p is ClosedIssueRowViewModel c) _openDossier(c.Card);
    });

    private ICommand? _ringCommand;
    public ICommand RingCommand => _ringCommand ??= new RelayCommand(p =>
    {
        if (p is not IssueWallCardViewModel wall) return;
        if (!wall.Card.CanClose) return;
        if (wall.Card.IncompleteNextStepCount > 0)
        {
            _ = _host.OpenDossierWithChecklistGuardAsync(wall.Card, wall.Card.IncompleteNextStepCount);
            return;
        }
        AppInteraction.Current.ShowCloseItem(_host, wall.Card);
    });

    public async Task LoadAsync(
        CancellationToken cancellationToken = default,
        bool includeAiReview = true)
    {
        ErrorText = "";
        try
        {
            var items = await _host.Query.GetAllAsync(cancellationToken);
            var issues = items.Where(ItemTypeSemantics.IsSiteIssue).ToList();
            Build(issues);
            if (includeAiReview)
                await LoadAiReviewAsync(issues, cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"问题库数据读取失败：{ex.Message}";
        }
    }

    public async Task RefreshAiReviewAsync(CancellationToken cancellationToken)
    {
        var issues = (await _host.Query.GetAllAsync(cancellationToken))
            .Where(ItemTypeSemantics.IsSiteIssue)
            .ToList();
        await LoadAiReviewAsync(issues, cancellationToken);
    }

    private async Task LoadAiReviewAsync(IReadOnlyList<SiteItem> issues, CancellationToken cancellationToken)
    {
        try
        {
            var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
            var month = issues.Where(item => TimeText.DayOf(item.CreatedAt) is { } day &&
                                             day.Year == today.Year && day.Month == today.Month).ToList();
            var open = issues.Where(item => !ItemTypeSemantics.IsClosed(item)).ToList();
            var overdue = open.Count(item => TimeText.DayOf(item.DueAt) is { } due && due < today);
            var categories = string.Join("，", CategoryOrder.Select(category =>
                $"{category}{month.Count(item => item.Category == category)}条"));
            var summary = $"本月问题{month.Count}条（{categories}）；未闭环{open.Count}条；复查超期{overdue}条。";
            var review = await _host.ReviewAsync(summary, cancellationToken);
            AiVerdictText = review.Text;
        }
        catch
        {
            AiVerdictText = "AI 判读暂不可用，仅展示数字统计";
        }
    }

    private void Build(List<SiteItem> issues)
    {
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        bool IsClosed(SiteItem i) => ItemTypeSemantics.IsClosed(i);

        var open = issues.Where(i => !IsClosed(i)).ToList();
        OpenCount = open.Count;
        _closedIssues = issues.Where(IsClosed)
            .OrderByDescending(i => i.ClosedAt, StringComparer.Ordinal)
            .ToList();

        // ══ 问题墙：四类固定分列；未归类归入「待归类」第五列（有值才出现） ══
        Columns.Clear();
        for (var i = 0; i < CategoryOrder.Count; i++)
        {
            var cat = CategoryOrder[i];
            var cards = open.Where(item => item.Category == cat).Select(item => MakeWallCard(item, today)).ToList();
            if (cards.Count == 0) continue; // CR-099：空泳道不显示（生产里「进度」常年 0 条）
            Columns.Add(new IssueColumnViewModel
            {
                Title = cat,
                TitleBrush = ChartPalette.CategoryAccentShades[i],
                Cards = cards,
            });
        }
        var others = open.Where(item => !CategoryOrder.Contains(item.Category))
            .Select(item => MakeWallCard(item, today, showCategory: true)).ToList();
        if (others.Count > 0)
        {
            Columns.Add(new IssueColumnViewModel
            {
                Title = "其他",
                TitleBrush = ChartPalette.Unclassified,
                Cards = others,
            });
        }
        WallEmpty = open.Count == 0;

        // ══ 统计面板（内存计算） ══
        BuildMonthCategory(issues, today);
        BuildSeverity(issues);
        BuildTopAreas(issues);
        BuildTrend(issues, today);
        BuildAvgClose(_closedIssues);
        BuildOverdue(open, today);
        ApplyArchiveFilter();
    }

    private IssueWallCardViewModel MakeWallCard(SiteItem i, DateOnly today, bool showCategory = false)
    {
        var card = new ItemCardViewModel(i);
        var createdDay = Services.TimeText.DayOf(i.CreatedAt);
        var dueDay = Services.TimeText.DayOf(i.DueAt);
        var foundDays = createdDay is { } c ? today.DayNumber - c.DayNumber : 0;
        // CR-098：「其他」泳道的卡片把原类别写在副行（协调 / 未确定 …），别的泳道副行放部位；
        // 部位从未填过（0/58）时不显示占位「部位 —」（razor 已按 "—" 结尾判空）。
        var subText = showCategory && !string.IsNullOrWhiteSpace(i.Category)
            ? i.Category
            : (string.IsNullOrWhiteSpace(i.SiteArea) ? "部位 —" : i.SiteArea);
        return new IssueWallCardViewModel
        {
            Card = card,
            Title = card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
            SiteAreaText = subText,
            SeverityText = string.IsNullOrWhiteSpace(i.Severity) ? "一般" : i.Severity,
            SeverityBrush = ChartPalette.OfSeverity(i.Severity),
            FoundDaysText = $"发现 {foundDays} 天",
            DueText = dueDay is { } d ? $"复查 {d.Month}-{d.Day}" : "复查 —",
            IsDueLate = dueDay is { } dd && dd < today,
            OpenCommand = OpenCommand,
            RingCommand = RingCommand,
        };
    }

    private void BuildMonthCategory(List<SiteItem> issues, DateOnly today)
    {
        var monthIssues = issues
            .Where(i => Services.TimeText.DayOf(i.CreatedAt) is { } d &&
                        d.Year == today.Year && d.Month == today.Month)
            .ToList();
        MonthCategoryTitle = $"本月各类问题（{today.Month} 月，{monthIssues.Count} 条）";

        var buckets = CategoryOrder
            .Select(c => (Label: c, Count: monthIssues.Count(i => i.Category == c)))
            .ToList();
        var other = monthIssues.Count(i => !CategoryOrder.Contains(i.Category));
        if (other > 0) buckets.Add(("待归类", other));

        var max = buckets.Count > 0 ? buckets.Max(b => b.Count) : 0;
        MonthCategoryRows.Clear();
        MonthCategoryLegend.Clear();
        foreach (var (label, count) in buckets)
        {
            if (count == 0) continue;
            var baseBrush = ChartPalette.Accent;
            var brush = label == "待归类"
                ? new SolidColorBrush(((SolidColorBrush)baseBrush).Color) { Opacity = 0.35 }
                : baseBrush;
            MonthCategoryRows.Add(new BarRowViewModel
            {
                Label = label,
                CountText = count.ToString(),
                Fraction = max > 0 ? (double)count / max : 0,
                BarBrush = brush,
            });
            MonthCategoryLegend.Add(new LegendItemViewModel { Label = label, DotBrush = brush });
        }
    }

    private void BuildSeverity(List<SiteItem> issues)
    {
        var buckets = SeverityOrder
            .Select(s => (Label: s, Count: issues.Count(i =>
                (string.IsNullOrWhiteSpace(i.Severity) ? "一般" : i.Severity) == s)))
            .ToList();
        var max = buckets.Max(b => b.Count);
        SeverityRows.Clear();
        SeverityLegend.Clear();
        foreach (var (label, count) in buckets)
        {
            var brush = ChartPalette.OfSeverity(label);
            SeverityRows.Add(new BarRowViewModel
            {
                Label = label,
                CountText = count.ToString(),
                Fraction = max > 0 ? (double)count / max : 0,
                BarBrush = brush,
            });
            SeverityLegend.Add(new LegendItemViewModel { Label = label, DotBrush = brush });
        }
    }

    private void BuildTopAreas(List<SiteItem> issues)
    {
        var top = issues
            .Where(i => !string.IsNullOrWhiteSpace(i.SiteArea))
            .GroupBy(i => i.SiteArea)
            .Select(g => (Label: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Label, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var max = top.Count > 0 ? top.Max(x => x.Count) : 0;
        TopAreaRows.Clear();
        foreach (var (label, count) in top)
        {
            TopAreaRows.Add(new BarRowViewModel
            {
                Label = label,
                CountText = count.ToString(),
                Fraction = max > 0 ? (double)count / max : 0,
                BarBrush = ChartPalette.Generic,
            });
        }
    }

    private void BuildTrend(List<SiteItem> issues, DateOnly today)
    {
        var first = new DateOnly(today.Year, today.Month, 1).AddMonths(-5);
        var months = Enumerable.Range(0, 6).Select(k => first.AddMonths(k)).ToList();
        var counts = months.Select(m => (Month: m, Count: issues.Count(i =>
            Services.TimeText.DayOf(i.CreatedAt) is { } d && d.Year == m.Year && d.Month == m.Month))).ToList();
        var max = counts.Max(x => x.Count);

        TrendRows.Clear();
        foreach (var (month, count) in counts)
        {
            TrendRows.Add(new TrendBarViewModel
            {
                Label = $"{month.Month}月",
                CountText = count.ToString(),
                Fraction = max > 0 ? (double)count / max : 0,
                BarBrush = ChartPalette.Generic,
            });
        }
        TrendLegend = $"{first.Year}年{first.Month}月 — {today.Year}年{today.Month}月 · 按发现月计数";
    }

    private void BuildAvgClose(List<SiteItem> closed)
    {
        var days = closed
            .Select(i => (Closed: Services.TimeText.DayOf(i.ClosedAt), Created: Services.TimeText.DayOf(i.CreatedAt)))
            .Where(x => x.Closed is not null && x.Created is not null)
            .Select(x => x.Closed!.Value.DayNumber - x.Created!.Value.DayNumber)
            .ToList();
        AvgCloseDaysText = days.Count > 0 ? $"{days.Average():0.#} 天" : "—";
        AvgCloseSubText = days.Count > 0 ? $"已闭环 {days.Count} 条平均" : "暂无已闭环样本";
    }

    private void BuildOverdue(List<SiteItem> open, DateOnly today)
    {
        OverdueRows.Clear();
        foreach (var i in open
                     .Where(i => Services.TimeText.DayOf(i.DueAt) is { } d && d < today)
                     .OrderBy(i => i.DueAt, StringComparer.Ordinal))
        {
            var due = Services.TimeText.DayOf(i.DueAt)!.Value;
            OverdueRows.Add(new OverdueRowViewModel
            {
                Card = new ItemCardViewModel(i),
                Title = i.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                MetaText = string.IsNullOrWhiteSpace(i.SiteArea) ? "部位 —" : i.SiteArea,
                OverdueDaysText = $"超期 {today.DayNumber - due.DayNumber} 天",
                OpenCommand = OpenCommand,
            });
        }
        OverdueCountText = $"{OverdueRows.Count} 条";
    }

    private void ApplyArchiveFilter()
    {
        var search = ArchiveSearch.Trim();
        var filtered = _closedIssues.Where(i =>
            search.Length == 0 ||
            i.Text.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            i.SiteArea.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            i.Result.Contains(search, StringComparison.OrdinalIgnoreCase));

        ClosedRows.Clear();
        foreach (var i in filtered)
        {
            var card = new ItemCardViewModel(i);
            var closedDay = Services.TimeText.DayOf(i.ClosedAt);
            var meta = new List<string>();
            if (!string.IsNullOrWhiteSpace(i.Category)) meta.Add(i.Category);
            if (!string.IsNullOrWhiteSpace(i.SiteArea)) meta.Add(i.SiteArea);
            meta.Add(closedDay is { } d ? $"闭环 {d.Month}-{d.Day}" : "闭环 —");
            ClosedRows.Add(new ClosedIssueRowViewModel
            {
                Card = card,
                Title = card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                MetaText = string.Join(" · ", meta),
                ResultText = card.ResultText,
                RectifyPhotos = ItemCardViewModel.ParseJsonArray(i.RectifyPhotos)
                    .Select(p => new PhotoViewModel(p)).ToList(),
                OpenCommand = OpenCommand,
            });
        }
        ArchiveCountText = search.Length == 0
            ? $"{ClosedRows.Count} 条"
            : $"筛选出 {ClosedRows.Count} / {_closedIssues.Count} 条";
        ArchiveEmpty = ClosedRows.Count == 0;
    }
}
