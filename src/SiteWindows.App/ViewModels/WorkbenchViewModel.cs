using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>置顶提醒栏条目：打开（卷宗）/推迟/完成。</summary>
public sealed class ReminderItemViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string TimeText { get; init; }
    /// <summary>逾期条目专用：前缀「逾期 N 天」红色，后缀「 · 截止 M-D」灰色。</summary>
    public string OverdueText { get; init; } = "";
    public string DueSuffixText { get; init; } = "";
    /// <summary>逾期类时间文字用红色。</summary>
    public bool IsLate { get; init; }
    public ICommand? OpenCommand { get; set; }
    public ICommand? PostponeCommand { get; set; }
    public ICommand? CompleteCommand { get; set; }
}

/// <summary>置顶提醒栏三组之一：该开始准备的 / 已逾期 / 今天到期。</summary>
public sealed class ReminderGroupViewModel
{
    public required string Title { get; init; }
    public required IReadOnlyList<ReminderItemViewModel> Items { get; init; }
    /// <summary>已逾期组标题红色。</summary>
    public bool IsLateGroup { get; init; }
    public int Count => Items.Count;
    public string CountText => $"{Count} 条";
}

/// <summary>指标带一格：大数字 + 小标签（C2 .stats .s）。</summary>
public sealed class StatCellViewModel
{
    public required string NumberText { get; init; }
    public required string LabelText { get; init; }
    public bool IsCrit { get; init; }
    /// <summary>R1：值为 0 或「—」时降灰。</summary>
    public bool IsDim => NumberText == "0" || NumberText == "—";
}

/// <summary>R5 统计瓦片：色帽 + 大字数字 + 脚注（CV Rev 首页流量卡形态）。</summary>
public sealed class StatTileViewModel
{
    public required string Label { get; init; }
    public required string NumberText { get; init; }
    public required string FootText { get; init; }
    public required Brush CapBrush { get; init; }
    public bool IsCrit { get; init; }
}

/// <summary>待补全队列条目：显示 AI / 规则建议，确认入账前不写库。</summary>
public sealed class CompletionItemViewModel : ViewModelBase
{
    private static readonly string[] AllowedCategories = ["安全", "质量", "进度", "协调"];
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public required string TypeLabel { get; init; }
    /// <summary>缺失字段中文名列表，如「缺：分类、部位、下一步」。</summary>
    public required string MissingText { get; init; }
    /// <summary>规则版建议，如「分类 → 安全（默认）」；无规则可给时「—」。</summary>
    private string _suggestText = "—";
    public string SuggestText { get => _suggestText; init => _suggestText = value; }
    private string _suggestionSourceLabel = "规则建议";
    public string SuggestionSourceLabel
    {
        get => _suggestionSourceLabel;
        private set => Set(ref _suggestionSourceLabel, value);
    }
    public AiPrefillSuggestion? Suggestion { get; private set; }
    public ICommand? OpenCommand { get; set; }
    public ICommand? ConfirmCommand { get; set; }

    public void ApplySuggestion(AiPrefillSuggestion suggestion)
    {
        var model = Card.Model;
        var values = new List<string>();
        if (model.ItemType == "issue" && string.IsNullOrWhiteSpace(model.Category) &&
            AllowedCategories.Contains(suggestion.Category, StringComparer.Ordinal))
            values.Add($"分类 → {suggestion.Category}");
        if (string.IsNullOrWhiteSpace(model.SiteArea) && !string.IsNullOrWhiteSpace(suggestion.SiteArea))
            values.Add($"部位 → {suggestion.SiteArea}");
        if (string.IsNullOrWhiteSpace(model.LinkedNode) && !string.IsNullOrWhiteSpace(suggestion.LinkedNode))
            values.Add($"节点 → {suggestion.LinkedNode}");
        if (NextStepList.MissingNext(model.NextAction, model.NextSteps, isClosed: false) &&
            !string.IsNullOrWhiteSpace(suggestion.NextAction))
            values.Add($"下一步 → {suggestion.NextAction}");
        if (model.ItemType == "task" && string.IsNullOrWhiteSpace(model.DueAt) && TimeText.Parse(suggestion.DueAt) is { } due)
            values.Add($"截止 → {due:MM-dd HH:mm}");
        if (string.IsNullOrWhiteSpace(model.RemindAt) && TimeText.Parse(suggestion.RemindAt) is { } remind)
            values.Add($"提醒 → {remind:MM-dd HH:mm}");
        if (values.Count == 0) return;
        Suggestion = suggestion;
        SuggestionSourceLabel = suggestion.Source == "ai" ? "AI 建议" : "规则建议";
        _suggestText = string.Join("；", values);
        Raise(nameof(SuggestText));
    }
}

/// <summary>条形行（C2 .bar）：标签 + 轨道填充 + 右侧计数；Fraction ∈ [0,1]。</summary>
public sealed class BarRowViewModel
{
    public required string Label { get; init; }
    public required string CountText { get; init; }
    public required double Fraction { get; init; }
    public required Brush BarBrush { get; init; }
}

/// <summary>图例色点 + 文字。</summary>
public sealed class LegendItemViewModel
{
    public required string Label { get; init; }
    public required Brush DotBrush { get; init; }
}

/// <summary>键值行（C2 .kv）。</summary>
public sealed class KvRowViewModel
{
    public required string Key { get; init; }
    public required string Value { get; init; }
    public bool IsCrit { get; init; }
    public bool IsGood { get; init; }
}

/// <summary>
/// 今日工作台（U2 四区）：置顶提醒栏 / 焦点行+指标带 / 待补全队列 / 底部三卡。
/// F3：推迟（三档预设）、完成（闭环弹窗）、确认入账（补全面板）均经 IWriteHost 接真。
/// 断流红条预留控件默认隐藏（W2 同步接入后才做真实判断）。
/// </summary>
public sealed class WorkbenchViewModel : ViewModelBase
{
    private static readonly string[] CategoryOrder = ["安全", "质量", "进度", "协调"];

    private readonly IWriteHost _host;
    private readonly Action<ItemCardViewModel> _openDossier;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly HashSet<string> _handledObligationIds = [];
    private ObligationSuggestion? _obligationSuggestion;

    public WorkbenchViewModel(IWriteHost host, Action<ItemCardViewModel> openDossier)
    {
        _host = host;
        _openDossier = openDossier;
        AcceptObligationCommand = new RelayCommand(async _ => await AcceptObligationAsync());
        IgnoreObligationCommand = new RelayCommand(_ => IgnoreObligations());
    }

    // ══ ① 置顶提醒栏 ══
    public ObservableCollection<ReminderGroupViewModel> ReminderGroups { get; } = [];

    private bool _hasReminders;
    public bool HasReminders
    {
        get => _hasReminders;
        private set => Set(ref _hasReminders, value);
    }

    // ══ ② 焦点行 + 指标带 ══
    private string _focusMain = "";
    public string FocusMain
    {
        get => _focusMain;
        private set => Set(ref _focusMain, value);
    }

    private string _focusSub = "";
    public string FocusSub
    {
        get => _focusSub;
        private set => Set(ref _focusSub, value);
    }

    /// <summary>焦点行主句红色（有逾期时）。</summary>
    private bool _focusMainIsCrit;
    public bool FocusMainIsCrit
    {
        get => _focusMainIsCrit;
        private set => Set(ref _focusMainIsCrit, value);
    }

    public ObservableCollection<StatCellViewModel> Stats { get; } = [];

    // ══ R5 顶部四枚统计瓦片（数据全部来自 Build 已载入的 items/nodes，零新查询） ══
    public ObservableCollection<StatTileViewModel> StatTiles { get; } = [];

    // ══ ③ 待补全队列 ══
    public ObservableCollection<CompletionItemViewModel> CompletionQueue { get; } = [];

    private bool _hasCompletionQueue;
    public bool HasCompletionQueue
    {
        get => _hasCompletionQueue;
        private set => Set(ref _hasCompletionQueue, value);
    }

    private string _queueCountText = "";
    public string QueueCountText
    {
        get => _queueCountText;
        private set => Set(ref _queueCountText, value);
    }

    private bool _hasObligationSuggestion;
    public bool HasObligationSuggestion
    {
        get => _hasObligationSuggestion;
        private set => Set(ref _hasObligationSuggestion, value);
    }

    private string _obligationSourceLabel = "AI 识别的疑似待办";
    public string ObligationSourceLabel
    {
        get => _obligationSourceLabel;
        private set => Set(ref _obligationSourceLabel, value);
    }

    private string _obligationText = "";
    public string ObligationText { get => _obligationText; private set => Set(ref _obligationText, value); }
    public ICommand AcceptObligationCommand { get; }
    public ICommand IgnoreObligationCommand { get; }

    /// <summary>同步卡「立即同步」按钮复用主窗命令。</summary>
    public ICommand SyncNowCommand => _host.SyncNowCommand;

    // ══ ④ 底部三卡 ══
    public ObservableCollection<BarRowViewModel> IssueDistRows { get; } = [];
    public ObservableCollection<LegendItemViewModel> IssueDistLegend { get; } = [];
    private string _issueDistSub = "";
    public string IssueDistSub
    {
        get => _issueDistSub;
        private set => Set(ref _issueDistSub, value);
    }

    public ObservableCollection<BarRowViewModel> ProgressRows { get; } = [];
    private string _progressSub = "";
    public string ProgressSub
    {
        get => _progressSub;
        private set => Set(ref _progressSub, value);
    }

    private string _progressLegend = "";
    public string ProgressLegend
    {
        get => _progressLegend;
        private set => Set(ref _progressLegend, value);
    }

    public ObservableCollection<KvRowViewModel> SyncRows { get; } = [];
    public string SyncLegend => string.IsNullOrWhiteSpace(_host.SyncOutageWarning)
        ? "云盘兜底 · 未检测到断流"
        : _host.SyncOutageWarning;

    /// <summary>断流红条：本阶段不做真实判断，预留控件默认隐藏。</summary>
    public bool IsStaleBannerVisible => false;

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    // ══ 命令（F3 写路径：推迟 / 完成闭环 / 确认入账） ══
    private ICommand? _openCommand;
    public ICommand OpenCommand => _openCommand ??= new RelayCommand(p =>
    {
        if (p is ReminderItemViewModel r) _openDossier(r.Card);
        else if (p is CompletionItemViewModel c) _openDossier(c.Card);
    });

    private ICommand? _postponeCommand;
    public ICommand PostponeCommand => _postponeCommand ??= new RelayCommand(p =>
    {
        if (p is ReminderItemViewModel r) AppInteraction.Current.ShowPostponeItem(_host, r.Card);
    });

    private ICommand? _completeCommand;
    public ICommand CompleteCommand => _completeCommand ??= new RelayCommand(async p =>
    {
        if (p is not ReminderItemViewModel r) return;
        if (r.Card.IncompleteNextStepCount > 0)
        {
            await _host.OpenDossierWithChecklistGuardAsync(r.Card, r.Card.IncompleteNextStepCount);
            return;
        }
        AppInteraction.Current.ShowCloseItem(_host, r.Card);
    });

    private ICommand? _confirmCommand;
    public ICommand ConfirmCommand => _confirmCommand ??= new RelayCommand(p =>
    {
        if (p is CompletionItemViewModel c) AppInteraction.Current.ShowCompleteItem(_host, c.Card, c.Suggestion);
    });

    public async Task LoadAsync(
        CancellationToken cancellationToken = default,
        bool includeSuggestions = true)
    {
        await _loadGate.WaitAsync(cancellationToken);
        ErrorText = "";
        try
        {
            var items = await _host.Query.GetAllAsync(cancellationToken);
            var nodes = await _host.Query.GetProgressNodesAsync(cancellationToken);
            Build(items, nodes);
            if (includeSuggestions)
                await LoadPrefillSuggestionsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"工作台数据读取失败：{ex.Message}";
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task LoadPrefillSuggestionsAsync(CancellationToken cancellationToken)
    {
        if (CompletionQueue.Count == 0) return;
        using var concurrency = new SemaphoreSlim(3, 3);
        var tasks = CompletionQueue.Select(async row =>
        {
            await concurrency.WaitAsync(cancellationToken);
            try
            {
                var suggestion = await _host.PrefillAsync(row.Card.Text, cancellationToken);
                row.ApplySuggestion(suggestion);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 单条 AI 建议失败保留原规则建议，不影响队列与写路径。
            }
            finally
            {
                concurrency.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    public async Task LoadObligationSuggestionsAsync(CancellationToken cancellationToken)
    {
        if (_host.AreObligationsIgnoredToday)
        {
            HasObligationSuggestion = false;
            return;
        }
        try
        {
            var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
            var texts = (await _host.Query.GetAllAsync(cancellationToken))
                .Where(item => TimeText.DayOf(item.CreatedAt) == today && !string.IsNullOrWhiteSpace(item.Text))
                .Select(item => new DailyTextInput(item.Id, item.Text))
                .ToList();
            if (texts.Count == 0)
            {
                HasObligationSuggestion = false;
                return;
            }

            var suggestions = await _host.ScanObligationsAsync(texts, cancellationToken);
            _obligationSuggestion = suggestions.FirstOrDefault(s => !_handledObligationIds.Contains(s.TextId));
            if (_obligationSuggestion is null)
            {
                HasObligationSuggestion = false;
                return;
            }
            ObligationSourceLabel = _obligationSuggestion.Source == "ai"
                ? "AI 识别的疑似待办"
                : "规则识别的疑似待办";
            ObligationText = $"{_obligationSuggestion.Label} · {FirstLine(_obligationSuggestion.Text)}";
            HasObligationSuggestion = true;
        }
        catch (Exception ex)
        {
            ErrorText = $"疑似待办扫描暂不可用：{ex.Message}";
            HasObligationSuggestion = false;
        }
    }

    private async Task AcceptObligationAsync()
    {
        var suggestion = _obligationSuggestion;
        if (suggestion is null) return;
        AiPrefillSuggestion? prefill = null;
        try
        {
            prefill = await _host.PrefillAsync(suggestion.Text);
        }
        catch
        {
            // 仍可把原文送入未提交的新建弹窗。
        }
        _handledObligationIds.Add(suggestion.TextId);
        HasObligationSuggestion = false;
        _host.OpenNewItem(new NewItemPrefill(
            suggestion.Text,
            "task",
            prefill?.DueAt ?? "",
            prefill?.RemindAt ?? "",
            prefill?.SiteArea ?? "",
            prefill?.LinkedNode ?? "",
            prefill?.NextAction ?? ""));
    }

    private void IgnoreObligations()
    {
        _host.IgnoreObligationsToday();
        HasObligationSuggestion = false;
    }

    private void Build(IReadOnlyList<SiteItem> items, IReadOnlyList<ProgressNode> nodes)
    {
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        bool Unclosed(SiteItem i) =>
            i.ItemType is "issue" or "task" && i.Status != "已闭环" && string.IsNullOrEmpty(i.ClosedAt);

        var open = items.Where(Unclosed).ToList();
        static DateOnly? DayOf(string raw) => Services.TimeText.DayOf(raw);

        // ① 置顶提醒栏三组（组内按各自时间升序）
        var preparing = open
            .Where(i => DayOf(i.RemindAt) is { } d && d <= today)
            .OrderBy(i => i.RemindAt, StringComparer.Ordinal)
            .Select(i => MakeReminder(i, RemindTimeText(i), isLate: false))
            .ToList();
        var overdue = open
            .Where(i => DayOf(i.DueAt) is { } d && d < today)
            .OrderBy(i => i.DueAt, StringComparer.Ordinal)
            .Select(i =>
            {
                var (overdueText, suffix) = OverdueTimeText(i, today);
                return MakeReminder(i, overdueText + suffix, isLate: true, overdueText, suffix);
            })
            .ToList();
        var dueToday = open
            .Where(i => DayOf(i.DueAt) is { } d && d == today)
            .OrderBy(i => i.DueAt, StringComparer.Ordinal)
            .Select(i => MakeReminder(i, DueTodayText(i), isLate: false))
            .ToList();

        ReminderGroups.Clear();
        if (preparing.Count > 0)
            ReminderGroups.Add(new ReminderGroupViewModel { Title = "该开始准备的", Items = preparing });
        if (overdue.Count > 0)
            ReminderGroups.Add(new ReminderGroupViewModel { Title = "已逾期", Items = overdue, IsLateGroup = true });
        if (dueToday.Count > 0)
            ReminderGroups.Add(new ReminderGroupViewModel { Title = "今天到期", Items = dueToday });
        HasReminders = ReminderGroups.Count > 0;

        // ② 焦点行 + 指标带
        var noNext = open.Count(i => NextStepList.MissingNext(i.NextAction, i.NextSteps, isClosed: false));
        var overdueNoNext = open.Count(i =>
            DayOf(i.DueAt) is { } d && d < today &&
            NextStepList.MissingNext(i.NextAction, i.NextSteps, isClosed: false));
        if (overdue.Count > 0)
        {
            FocusMain = $"{overdue.Count} 件逾期";
            FocusSub = overdueNoNext > 0 ? $" · 其中 {overdueNoNext} 件还没写下一步" : "，下一步都已写明";
            FocusMainIsCrit = true;
        }
        else
        {
            FocusMain = "今天没有逾期事项";
            FocusSub = noNext > 0 ? $" · {noNext} 件还没写下一步" : "";
            FocusMainIsCrit = false;
        }

        var openIssues = open.Count(i => i.ItemType == "issue");
        var openTasks = open.Count(i => i.ItemType == "task");
        var leaves = nodes.Where(n => n.IsLeaf == 1).ToList();
        var doneLeaves = leaves.Count(n => n.Status == "已完成" || !string.IsNullOrWhiteSpace(n.ActualFinishDate));
        var pct = leaves.Count > 0 ? (int)Math.Round(doneLeaves * 100.0 / leaves.Count) : 0;

        BuildStatTiles(items, open, openTasks, openIssues, today);

        Stats.Clear();
        Stats.Add(new StatCellViewModel { NumberText = overdue.Count.ToString(), LabelText = "已逾期", IsCrit = overdue.Count > 0 });
        Stats.Add(new StatCellViewModel { NumberText = noNext.ToString(), LabelText = "缺下一步", IsCrit = noNext > 0 });
        Stats.Add(new StatCellViewModel { NumberText = openTasks.ToString(), LabelText = "在办事项" });
        Stats.Add(new StatCellViewModel { NumberText = openIssues.ToString(), LabelText = "未闭环问题", IsCrit = openIssues > 0 });
        Stats.Add(new StatCellViewModel { NumberText = $"{doneLeaves}/{leaves.Count}", LabelText = $"节点完成 {pct}%" });
        Stats.Add(new StatCellViewModel { NumberText = "—", LabelText = "最近日报" });

        // ③ 待补全队列（02§五：仅未闭环；issue 缺 分类|部位|下一步，task 缺 截止|下一步）
        CompletionQueue.Clear();
        foreach (var i in open)
        {
            var missing = MissingFields(i);
            if (missing.Count == 0) continue;
            var realSuggests = missing
                .Select(m => m.Suggest)
                .Where(s => !s.EndsWith("—"))
                .ToList();
            CompletionQueue.Add(new CompletionItemViewModel
            {
                Card = new ItemCardViewModel(i),
                Title = FirstLine(i.Text),
                TypeLabel = i.ItemType == "issue" ? "问题" : "任务",
                MissingText = "缺：" + string.Join("、", missing.Select(m => m.Label)),
                SuggestText = string.Join("；", realSuggests),
                OpenCommand = OpenCommand,
                ConfirmCommand = ConfirmCommand,
            });
        }
        HasCompletionQueue = CompletionQueue.Count > 0;
        QueueCountText = $"{CompletionQueue.Count} 条";

        // ④ 底部三卡
        BuildIssueDist(items);
        BuildProgress(leaves, doneLeaves, today);
        BuildSyncRows();
    }

    private static DateOnly MondayOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>R5 四枚统计瓦片：今日待办 / 已逾期 / 待复查问题 / 本周闭环。全部取自已载入内存的数据。</summary>
    private void BuildStatTiles(
        IReadOnlyList<SiteItem> items,
        IReadOnlyList<SiteItem> open,
        int openTasks,
        int openIssues,
        DateOnly today)
    {
        static DateOnly? DayOfClosed(SiteItem i) =>
            !string.IsNullOrWhiteSpace(i.ClosedAt) ? Services.TimeText.DayOf(i.ClosedAt) : null;
        static DateOnly? DayOfCreated(SiteItem i) => Services.TimeText.DayOf(i.CreatedAt);

        var overdueItems = open
            .Where(i => Services.TimeText.DayOf(i.DueAt) is { } d && d < today)
            .ToList();
        var weekStart = MondayOf(today);
        var lastWeekStart = weekStart.AddDays(-7);
        var closed = items.Where(i => i.Status == "已闭环").ToList();
        var closedToday = closed.Count(i => DayOfClosed(i) == today);
        var closedThisWeek = closed.Count(i => DayOfClosed(i) is { } d && d >= weekStart && d <= today);
        var closedLastWeek = closed.Count(i => DayOfClosed(i) is { } d && d >= lastWeekStart && d < weekStart);
        var maxOverdueDays = overdueItems
            .Select(i => Services.TimeText.DayOf(i.DueAt))
            .Where(d => d is { })
            .Select(d => today.DayNumber - d!.Value.DayNumber)
            .DefaultIfEmpty(0)
            .Max();
        var issuesNewThisWeek = items.Count(i =>
            i.ItemType == "issue" && DayOfCreated(i) is { } d && d >= weekStart && d <= today);
        var closedDelta = closedThisWeek - closedLastWeek;

        var capAccent = ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);
        var capCrit = ThemeService.ResolveBrush("CritBrush", Brushes.Red);
        var capWarn = ThemeService.ResolveBrush("WarnBrush", Brushes.Orange);
        var capGood = ThemeService.ResolveBrush("GoodBrush", Brushes.Green);

        StatTiles.Clear();
        StatTiles.Add(new StatTileViewModel
        {
            Label = "今日待办",
            NumberText = openTasks.ToString(),
            FootText = $"已完成 {closedToday} 项",
            CapBrush = capAccent,
        });
        StatTiles.Add(new StatTileViewModel
        {
            Label = "已逾期",
            NumberText = overdueItems.Count.ToString(),
            FootText = overdueItems.Count > 0 ? $"最久 {maxOverdueDays} 天" : "全部按期",
            CapBrush = capCrit,
            IsCrit = overdueItems.Count > 0,
        });
        StatTiles.Add(new StatTileViewModel
        {
            Label = "待复查问题",
            NumberText = openIssues.ToString(),
            FootText = $"本周新增 {issuesNewThisWeek} 项",
            CapBrush = capWarn,
        });
        StatTiles.Add(new StatTileViewModel
        {
            Label = "本周闭环",
            NumberText = closedThisWeek.ToString(),
            FootText = closedDelta >= 0 ? $"较上周 +{closedDelta}" : $"较上周 {closedDelta}",
            CapBrush = capGood,
        });
    }

    private ReminderItemViewModel MakeReminder(SiteItem i, string timeText, bool isLate, string overdueText = "", string dueSuffixText = "") => new()
    {
        Card = new ItemCardViewModel(i),
        Title = FirstLine(i.Text),
        TimeText = timeText,
        OverdueText = overdueText,
        DueSuffixText = dueSuffixText,
        IsLate = isLate,
        OpenCommand = OpenCommand,
        PostponeCommand = PostponeCommand,
        CompleteCommand = CompleteCommand,
    };

    private static string RemindTimeText(SiteItem i)
    {
        var time = Services.TimeText.HourMinute(i.RemindAt);
        var day = Services.TimeText.MonthDay(i.RemindAt);
        return time is "" or "00:00" ? $"该准备 · {day}" : $"该准备 · {day} {time}";
    }

    private static (string overdue, string suffix) OverdueTimeText(SiteItem i, DateOnly today)
    {
        var due = Services.TimeText.DayOf(i.DueAt);
        var days = due is { } d ? today.DayNumber - d.DayNumber : 0;
        return ($"逾期 {days} 天", $" · 截止 {Services.TimeText.MonthDay(i.DueAt)}");
    }

    private static string DueTodayText(SiteItem i)
    {
        var time = Services.TimeText.HourMinute(i.DueAt);
        return time is "" or "00:00" ? "今天到期" : $"今天 {time} 到期";
    }

    /// <summary>待补全缺失字段（含规则版建议；无规则可给的字段建议为「—」）。</summary>
    private static List<(string Label, string Suggest)> MissingFields(SiteItem i)
    {
        var list = new List<(string, string)>();
        if (i.ItemType == "issue")
        {
            if (string.IsNullOrWhiteSpace(i.Category)) list.Add(("分类", "分类 → 安全（默认）"));
            if (string.IsNullOrWhiteSpace(i.SiteArea)) list.Add(("部位", "部位 → —"));
            if (NextStepList.MissingNext(i.NextAction, i.NextSteps, isClosed: false)) list.Add(("下一步", "下一步 → —"));
        }
        else if (i.ItemType == "task")
        {
            if (string.IsNullOrWhiteSpace(i.DueAt)) list.Add(("截止", "截止 → —"));
            if (NextStepList.MissingNext(i.NextAction, i.NextSteps, isClosed: false)) list.Add(("下一步", "下一步 → —"));
        }
        return list;
    }

    private void BuildIssueDist(IReadOnlyList<SiteItem> items)
    {
        var issues = items.Where(i => i.ItemType == "issue").ToList();
        var buckets = CategoryOrder
            .Select(c => (Label: c, Count: issues.Count(i => i.Category == c)))
            .ToList();
        var other = issues.Count(i => !CategoryOrder.Contains(i.Category));
        if (other > 0) buckets.Add(("待归类", other));

        var max = buckets.Count > 0 ? buckets.Max(b => b.Count) : 0;
        IssueDistRows.Clear();
        IssueDistLegend.Clear();
        foreach (var (label, count) in buckets)
        {
            if (count == 0) continue;
            var baseBrush = ChartPalette.Accent;
            var brush = label == "待归类"
                ? new SolidColorBrush(((SolidColorBrush)baseBrush).Color) { Opacity = 0.35 }
                : baseBrush;
            IssueDistRows.Add(new BarRowViewModel
            {
                Label = label,
                CountText = count.ToString(),
                Fraction = max > 0 ? (double)count / max : 0,
                BarBrush = brush,
            });
            IssueDistLegend.Add(new LegendItemViewModel { Label = label, DotBrush = brush });
        }
        IssueDistSub = $"历史 {issues.Count} 条";
    }

    private void BuildProgress(List<ProgressNode> leaves, int doneLeaves, DateOnly today)
    {
        var rolling = leaves.Count(n => n.Status is not ("已完成" or "未开始") && string.IsNullOrWhiteSpace(n.ActualFinishDate));
        var notStarted = leaves.Count - doneLeaves - rolling;
        var late = leaves.Count(n =>
            n.Status != "已完成" && string.IsNullOrWhiteSpace(n.ActualFinishDate) &&
            Services.TimeText.DayOf(n.TargetFinish) is { } t && t < today);

        var rows = new (string Label, int Count, Brush Brush)[]
        {
            ("已完成", doneLeaves, ChartPalette.Good),
            ("正常推进", rolling, ChartPalette.Generic),
            ("未开始", notStarted, ChartPalette.Unclassified),
        };

        ProgressRows.Clear();
        foreach (var (label, count, brush) in rows)
        {
            ProgressRows.Add(new BarRowViewModel
            {
                Label = label,
                CountText = count.ToString(),
                Fraction = leaves.Count > 0 ? (double)count / leaves.Count : 0,
                BarBrush = brush,
            });
        }
        ProgressSub = $"{leaves.Count} 个叶子节点";
        ProgressLegend = late > 0 ? $"滞后 {late}" : "滞后 0";
    }

    private void BuildSyncRows()
    {
        // Nit 10：同步通道行与图例绑定真实断流预警（与主窗红条同源），不再硬编码 W2 占位。
        var outage = string.IsNullOrWhiteSpace(_host.SyncOutageWarning);
        SyncRows.Clear();
        SyncRows.Add(new KvRowViewModel
        {
            Key = "同步通道",
            Value = outage ? "云盘兜底" : "断流",
            IsCrit = !outage,
        });
        SyncRows.Add(new KvRowViewModel { Key = "最近日报", Value = "—" });
        SyncRows.Add(new KvRowViewModel { Key = "上行待摄取", Value = "—" });
        SyncRows.Add(new KvRowViewModel { Key = "下行待投递", Value = "—" });
    }

    private static string FirstLine(string text) => TextUtil.FirstLine(text);
}
