using System.Collections.ObjectModel;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels.Dialogs;
using SiteWindows.App.Views.Dialogs;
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
/// 右侧卷宗抽屉（U3）：原文 + 照片 + 按天分节时间线。
/// F3：未闭环事项带补全面板（PatchAsync，与「确认入账」弹窗共用 CompletionPanelViewModel）；
/// 「补充说明」输入框（AppendTimelineAsync append_text），写后时间线即时追加显示。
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
                Raise(nameof(CanAppendSection));
                Raise(nameof(HasChecklist));
                Raise(nameof(CanToggleChecklist));
                Raise(nameof(CanTerminate));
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
    /// <summary>补充说明输入框：已归档（升格）随手记只读，不显示。</summary>
    public bool CanAppendSection => Item is not null && Item.Model.Archived == 0;

    // ══ CR-009 分条清单（卷宗内完整展示、可逐条勾选） ══
    public ObservableCollection<ChecklistStepViewModel> ChecklistSteps { get; } = [];
    public bool HasChecklist => ChecklistSteps.Count > 0;
    public bool CanToggleChecklist => Host is not null && Item is { IsClosable: true, IsClosed: false };
    public bool CanTerminate => Host is not null && Item is { IsClosable: true, IsClosed: false };

    private ICommand? _terminateCommand;
    public ICommand TerminateCommand => _terminateCommand ??= new RelayCommand(_ => Terminate());

    // ══ 补全面板（F3；未闭环 issue/task 显示） ══
    private CompletionPanelViewModel? _completion;
    public CompletionPanelViewModel? Completion
    {
        get => _completion;
        private set
        {
            if (Set(ref _completion, value)) Raise(nameof(HasCompletion));
        }
    }

    public bool HasCompletion => Completion is not null;

    private bool _isCompletionExpanded;
    public bool IsCompletionExpanded
    {
        get => _isCompletionExpanded;
        set
        {
            if (Set(ref _isCompletionExpanded, value)) Raise(nameof(CompletionToggleText));
        }
    }

    private ICommand? _toggleCompletionCommand;
    public ICommand ToggleCompletionCommand => _toggleCompletionCommand ??= new RelayCommand(_ =>
        IsCompletionExpanded = !IsCompletionExpanded);

    public string CompletionToggleText => IsCompletionExpanded ? "收起" : "展开";

    // ══ 补充说明（F3，AppendTimelineAsync append_text） ══
    private string _appendText = "";
    public string AppendText
    {
        get => _appendText;
        set
        {
            if (Set(ref _appendText, value)) Raise(nameof(CanAppend));
        }
    }

    public bool CanAppend => !string.IsNullOrWhiteSpace(AppendText);

    private ICommand? _appendCommand;
    public ICommand AppendCommand => _appendCommand ??= new RelayCommand(async _ => await AppendAsync());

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
        AppendText = "";
        BuildChecklist(card);
        // 补全面板：未闭环的 issue/task 显示；待补全的默认展开
        Completion = Host is not null && card.IsClosable && !card.IsClosed
            ? new CompletionPanelViewModel(Host, card)
            : null;
        IsCompletionExpanded = card.NeedsCompletion;
        Raise(nameof(CompletionToggleText));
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

    /// <summary>补充说明追加（F3）：AppendTimelineAsync append_text，写后时间线即时刷新。</summary>
    public async Task AppendAsync()
    {
        if (Host is null || Item is null || string.IsNullOrWhiteSpace(AppendText)) return;
        ErrorText = "";
        try
        {
            await Host.Writer.AppendTimelineAsync(
                Item.Id, new TimelineAppendRequest("append_text", AppendText.Trim()));
            AppendText = "";
            Host.ShowToast("已追加补充说明");
            await ReloadTimelineAsync(Host.Query, Item.Id);
            await Host.RefreshOthersAsync();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message; // Core 错误文案原样透出
        }
    }

    private void BuildChecklist(ItemCardViewModel card)
    {
        ChecklistSteps.Clear();
        foreach (var (step, index) in card.NextSteps.Select((step, index) => (step, index)))
            ChecklistSteps.Add(new ChecklistStepViewModel(index, step, ToggleChecklistStepAsync));
        Raise(nameof(HasChecklist));
        Raise(nameof(CanToggleChecklist));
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
                CloseItemDialog.Show(Host, new ItemCardViewModel(written), CloseMode.Normal);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message; // Core 拒绝文案原样透出
            step.RestoreVisual();
        }
    }

    private void Terminate()
    {
        if (Host is null || Item is null || !CanTerminate) return;
        CloseItemDialog.Show(Host, Item, CloseMode.Terminate);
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
