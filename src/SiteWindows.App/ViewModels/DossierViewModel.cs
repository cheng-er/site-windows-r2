using System.Collections.ObjectModel;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

public sealed class TimelineEntryViewModel
{
    public required string TimeText { get; init; }
    public required string ActionLabel { get; init; }
    public required string ByText { get; init; }
    public required string Content { get; init; }
}

/// <summary>卷宗时间线按天分节（01 定稿 F8 / U3），倒序。</summary>
public sealed class TimelineDaySectionViewModel
{
    public required string Header { get; init; }
    public required IReadOnlyList<TimelineEntryViewModel> Entries { get; init; }
}

/// <summary>
/// 右侧卷宗抽屉（R1）：只读化，宽 480。
/// 编辑走居中弹窗（复用确认入账弹窗形态），下一步清单仍可勾选（操作非编辑）。
/// </summary>
public sealed class DossierViewModel : ViewModelBase
{
    /// <summary>F3 写宿主（MainViewModel 初始化后注入）。</summary>
    public IWriteHost? Host { get; set; }

    private ItemCardViewModel? _item;
    public ItemCardViewModel? Item
    {
        get => _item;
        private set
        {
            if (Set(ref _item, value))
            {
                Raise(nameof(HasItem));
                Raise(nameof(TitleText));
                Raise(nameof(HasLinkedNode));
                Raise(nameof(HasPhotos));
                Raise(nameof(HasChecklist));
                Raise(nameof(CanToggleChecklist));
                Raise(nameof(CanClose));
                Raise(nameof(CanTerminate));
                Raise(nameof(IncompleteStepText));
                Raise(nameof(CompletionIgnored));
                Raise(nameof(CanToggleCompletionIgnored));
                Raise(nameof(CompletionIgnoreToggleText));
                Raise(nameof(CompletionIgnoreHint));
            }
        }
    }

    public bool HasItem => Item is not null;

    public string TitleText
    {
        get
        {
            var firstLine = Item?.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return firstLine.Length > 40 ? firstLine[..40] + "…" : firstLine;
        }
    }

    public bool HasLinkedNode => !string.IsNullOrWhiteSpace(Item?.LinkedNode);
    public bool HasPhotos => Item?.HasPhotos is true;

    // ══ CR-009 分条清单（卷宗内完整展示、可逐条勾选） ══
    public ObservableCollection<ChecklistStepViewModel> ChecklistSteps { get; } = [];
    public bool HasChecklist => ChecklistSteps.Count > 0;
    public bool CanToggleChecklist => Host is not null && Item is { CanClose: true, IsClosed: false };
    public bool CanClose => Host is not null && Item is { CanClose: true, IsClosed: false };
    public bool CanTerminate => Host is not null && Item is { CanClose: true, IsClosed: false };
    public string IncompleteStepText => Item is { IncompleteNextStepCount: > 0 } c
        ? $"还有 {c.IncompleteNextStepCount} 条未完成"
        : "";

    // ══ CR-100 待补全豁免（本地状态，不同步） ══

    /// <summary>已被标记为「不补全」。</summary>
    public bool CompletionIgnored => Item?.Model.CompletionIgnored != 0;

    /// <summary>只有能进待补全队列的类型（问题 / 待办）且未闭环时，这个开关才有意义。</summary>
    public bool CanToggleCompletionIgnored =>
        Host is not null && Item is { CanClose: true, IsClosed: false };

    public string CompletionIgnoreToggleText => CompletionIgnored ? "重新纳入待补全" : "不补全";

    public string CompletionIgnoreHint => CompletionIgnored
        ? "已移出待补全队列"
        : "把这条移出工作台的待补全队列";

    private ICommand? _toggleCompletionIgnoredCommand;
    public ICommand ToggleCompletionIgnoredCommand => _toggleCompletionIgnoredCommand ??= new RelayCommand(
        async _ =>
        {
            if (Host is null || Item is null || !CanToggleCompletionIgnored) return;
            var updated = await Host.Writer.SetCompletionIgnoredAsync(Item.Id, !CompletionIgnored);
            await Host.RefreshAfterItemWriteAsync(updated);
        },
        onError: ex => AppInteraction.Current.Alert("操作失败", ex.Message));

    private ICommand? _closeCommand;
    public ICommand CloseCommand => _closeCommand ??= new RelayCommand(_ =>
    {
        if (Host is null || Item is null) return;
        AppInteraction.Current.ShowCloseItem(Host, Item, CloseMode.Normal);
    });

    private ICommand? _terminateCommand;
    public ICommand TerminateCommand => _terminateCommand ??= new RelayCommand(_ =>
    {
        if (Host is null || Item is null || !CanTerminate) return;
        AppInteraction.Current.ShowCloseItem(Host, Item, CloseMode.Terminate);
    });

    private ICommand? _editCommand;
    public ICommand EditCommand => _editCommand ??= new RelayCommand(_ =>
    {
        if (Host is null || Item is null) return;
        AppInteraction.Current.ShowCompleteItemEdit(Host, Item);
    });

    // ══ 信息区（只读 kv） ══
    public ObservableCollection<KvRowViewModel> InfoRows { get; } = [];

    public ObservableCollection<TimelineDaySectionViewModel> TimelineSections { get; } = [];

    private bool _timelineEmpty = true;
    public bool TimelineEmpty
    {
        get => _timelineEmpty;
        private set => Set(ref _timelineEmpty, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public async Task LoadAsync(IQueryService query, ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        Item = card;
        ErrorText = "";
        BuildChecklist(card);
        var nodes = await query.GetProgressNodesAsync(cancellationToken);
        BuildInfoRows(card, nodes);
        await ReloadTimelineAsync(query, card.Id, cancellationToken);
    }

    /// <summary>完成圈被未勾完分条拦下时，统一使用 Core 的精确拒绝文案。</summary>
    public void ShowUnfinishedStepsError(int incompleteCount)
    {
        if (incompleteCount <= 0) return;
        ErrorText = $"还有 {incompleteCount} 条下一步未完成";
    }

    /// <summary>F3 写后重载：取最新事项重建卡片与面板，时间线刷新；事项消失则报错。</summary>
    public async Task ReloadAsync(IQueryService query)
    {
        if (Item is null) return;
        var id = Item.Id;
        var fresh = (await query.GetAllAsync()).FirstOrDefault(i => i.Id == id);
        if (fresh is null)
        {
            ErrorText = "事项已不存在。";
            return;
        }
        await LoadAsync(query, new ItemCardViewModel(fresh));
    }

    private void BuildChecklist(ItemCardViewModel card)
    {
        ChecklistSteps.Clear();
        foreach (var (step, index) in card.NextSteps.Select((step, index) => (step, index)))
            ChecklistSteps.Add(new ChecklistStepViewModel(index, step, ToggleChecklistStepAsync));
        Raise(nameof(HasChecklist));
        Raise(nameof(CanToggleChecklist));
    }

    private void BuildInfoRows(ItemCardViewModel card, IReadOnlyList<ProgressNode> nodes)
    {
        InfoRows.Clear();
        void Add(string key, string? value)
        {
            InfoRows.Add(new KvRowViewModel
            {
                Key = key,
                Value = string.IsNullOrWhiteSpace(value) ? "—" : value,
            });
        }
        Add("分类", card.Model.Category);
        Add("部位", card.Model.SiteArea);
        Add("严重度", card.Model.Severity);
        Add("截止", FormatDate(card.Model.DueAt));
        Add("提醒", FormatDate(card.Model.RemindAt));
        Add("关联节点", FormatLinkedNodes(card.Model.LinkedNode, nodes));
    }

    private static string FormatLinkedNodes(string linkedNode, IReadOnlyList<ProgressNode> nodes)
    {
        var current = nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var ids = LinkedNodeReferences.ParseIds(linkedNode);
        if (ids.Count == 0)
        {
            return linkedNode;
        }

        return string.Join("，", ids.Select(id => current.TryGetValue(id, out var node)
            ? string.IsNullOrWhiteSpace(node.Title) ? id : $"{id}（{node.Title}）"
            : $"{id}（节点已移除）"));
    }

    private static string FormatDate(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        var dto = Services.TimeText.Parse(iso);
        return dto is null ? "" : $"{dto.Value.Month}-{dto.Value.Day} {dto.Value:HH:mm}";
    }

    private async Task ToggleChecklistStepAsync(ChecklistStepViewModel step)
    {
        if (Host is null || Item is null || Item.IsClosed) return;

        var markingDone = !step.IsDone;
        ErrorText = "";
        try
        {
            var written = await Host.Writer.SetStepDoneAsync(Item.Id, step.Index, markingDone);
            Host.ShowToast(markingDone ? "已完成下一步" : "已取消勾选下一步");
            await Host.RefreshAllAsync();

            // 最后一条完成后自动进入正常闭环框；result 仍由用户必填。
            if (markingDone && NextStepList.IncompleteCount(written.NextSteps) == 0)
                AppInteraction.Current.ShowCloseItem(Host, new ItemCardViewModel(written), CloseMode.Normal);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message; // Core 拒绝文案原样透出
            step.RestoreVisual();
        }
    }

    private async Task ReloadTimelineAsync(
        IQueryService query, string itemId, CancellationToken cancellationToken = default)
    {
        TimelineSections.Clear();
        TimelineEmpty = true;

        IReadOnlyList<TimelineEntry> entries;
        try
        {
            entries = await query.GetTimelineAsync(itemId, cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"时间线读取失败：{ex.Message}";
            return;
        }

        var sections = entries
            .Select(e => new { Entry = e, Day = Services.TimeText.DayOf(e.At) })
            .Where(x => x.Day is not null)
            .GroupBy(x => x.Day!.Value)
            .OrderByDescending(g => g.Key)
            .Select(g => new TimelineDaySectionViewModel
            {
                Header = Services.TimeText.SectionHeader(g.Key),
                Entries = g.OrderByDescending(x => x.Entry.Id)
                    .Select(x => new TimelineEntryViewModel
                    {
                        TimeText = Services.TimeText.HourMinute(x.Entry.At),
                        ActionLabel = ActionLabel(x.Entry.Action),
                        ByText = ByText(x.Entry.ByEnd),
                        Content = x.Entry.Content,
                    })
                    .ToList(),
            })
            .ToList();

        foreach (var s in sections) TimelineSections.Add(s);
        TimelineEmpty = sections.Count == 0;
    }

    /// <summary>时间线动作词表（02 数据字典）；未知值原样显示。</summary>
    private static string ActionLabel(string action) => action switch
    {
        "create" => "创建",
        "append_text" => "补充说明",
        "append_photo" => "追加照片",
        "status" => "状态变更",
        "due" => "时间调整",
        "promote" => "升格",
        "link" => "关联节点",
        "note" => "备注",
        "" => "记录",
        var a => a,
    };

    // 02 数据字典：by_end ∈ {sj, pc}
    private static string ByText(string byEnd) => byEnd switch
    {
        "" => "",
        "pc" or "win" => "电脑端",
        "sj" => "手机端",
        var s when s.Contains("phone") || s.Contains("mobile") || s.Contains("android") => "手机端",
        var s => s,
    };
}
