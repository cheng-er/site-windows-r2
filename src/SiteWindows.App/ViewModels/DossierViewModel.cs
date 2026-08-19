using System.Collections.ObjectModel;
using System.IO;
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

    /// <summary>删除成功后由外壳关上右栏。</summary>
    public Action? RequestClose { get; set; }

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
                Raise(nameof(HasSingleNextAction));
                Raise(nameof(SingleNextActionText));
                Raise(nameof(HasAnyStep));
                Raise(nameof(CanAddStep));
                Raise(nameof(AddStepPlaceholder));
                Raise(nameof(NoteText));
                Raise(nameof(DisplayNote));
                Raise(nameof(HasNote));
                Raise(nameof(CreatedFooterText));
                Raise(nameof(IsImportant));
                Raise(nameof(HasDue));
                Raise(nameof(DueLabel));
                Raise(nameof(DueIsLate));
                Raise(nameof(HasRemind));
                Raise(nameof(RemindLabel));
                Raise(nameof(ShowIssueTiles));
                Raise(nameof(HasCategory));
                Raise(nameof(CategoryLabel));
                Raise(nameof(HasSiteArea));
                Raise(nameof(SiteAreaLabel));
                Raise(nameof(HasSeverity));
                Raise(nameof(SeverityLabel));
                Raise(nameof(CanStar));
                Raise(nameof(CanDelete));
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

    public string TitleText =>
        Item?.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

    public bool HasLinkedNode => !string.IsNullOrWhiteSpace(Item?.LinkedNode);
    public bool HasPhotos => Item?.HasPhotos is true;

    // ══ CR-009 分条清单（卷宗内完整展示、可逐条勾选） ══
    public ObservableCollection<ChecklistStepViewModel> ChecklistSteps { get; } = [];
    public bool HasChecklist => ChecklistSteps.Count > 0;

    /// <summary>
    /// CR-009 单条兼容：只有一条时落在 next_action、next_steps 为空。
    /// 待办行读 NextActionText，卷宗原先只认分条，会把这条显示成「尚未填写」。
    /// </summary>
    public bool HasSingleNextAction =>
        Item is { HasNextSteps: false } card && !string.IsNullOrWhiteSpace(card.Model.NextAction);

    public string SingleNextActionText => HasSingleNextAction ? Item!.Model.NextAction : "";

    public bool HasAnyStep => HasChecklist || HasSingleNextAction;

    /// <summary>对标 To Do：未闭环事项可在卷宗标题卡里直接键入下一步，回车写入。</summary>
    public bool CanAddStep => CanClose;

    /// <summary>To Do 空态是「添加步骤」，已有步骤后换成「下一步」。</summary>
    public string AddStepPlaceholder => HasAnyStep ? "下一步" : "添加步骤";

    public string NoteText => Item is null ? "" : StripTitle(Item.Text, TitleText);

    /// <summary>备注卡展示：优先最近一条时间线备注，否则用原文第二段。</summary>
    public string DisplayNote
    {
        get
        {
            var latest = TimelineSections
                .SelectMany(s => s.Entries)
                .FirstOrDefault(e => e.ActionLabel is "备注" or "补充说明");
            if (latest is { Content.Length: > 0 }) return latest.Content;
            return NoteText;
        }
    }

    public bool HasNote => !string.IsNullOrWhiteSpace(DisplayNote);

    public string CreatedFooterText
    {
        get
        {
            if (Item is null) return "";
            var when = TimeText.DayOf(Item.Model.CreatedAt) is { } day ? $"{day.Month}月{day.Day}日" : "";
            var by = Item.SourceText;
            if (when.Length == 0) return by.Length == 0 ? "" : $"由{by}创建";
            return by.Length == 0 ? $"{when}创建" : $"{when}由{by}创建";
        }
    }

    public bool IsImportant => Item?.Model.Priority == "督办";
    public bool CanStar => Host is not null && Item is { CanClose: true };
    public bool CanDelete => Host is not null && Item is not null;

    public bool HasDue => !string.IsNullOrWhiteSpace(Item?.Model.DueAt);
    public string DueLabel => FormatTileDate(Item?.Model.DueAt);
    public bool DueIsLate => HasDue && Item is { IsClosed: false } &&
        TimeText.DayOf(Item.Model.DueAt) is { } day &&
        day < DateOnly.FromDateTime(TimeText.SiteNow().DateTime);

    public bool HasRemind => !string.IsNullOrWhiteSpace(Item?.Model.RemindAt);
    public string RemindLabel => FormatTileDate(Item?.Model.RemindAt, withTime: true);

    public bool ShowIssueTiles => Item?.IsSiteIssue is true;
    public bool HasCategory => !string.IsNullOrWhiteSpace(Item?.Model.Category);
    public string CategoryLabel => Item?.Model.Category ?? "";
    public bool HasSiteArea => !string.IsNullOrWhiteSpace(Item?.Model.SiteArea);
    public string SiteAreaLabel => Item?.Model.SiteArea ?? "";
    public bool HasSeverity => !string.IsNullOrWhiteSpace(Item?.Model.Severity);
    public string SeverityLabel => Item?.Model.Severity ?? "";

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
        if (Item.IncompleteNextStepCount > 0)
        {
            ShowUnfinishedStepsError(Item.IncompleteNextStepCount);
            return;
        }
        // 闭环说明要进日报与档案，必须过弹窗；CR-100 之后它可以留空（写入口补默认文案），
        // 但"留空"是用户按了确认之后的选择，不是替用户跳过这一步。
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

    private ICommand? _addStepCommand;
    public ICommand AddStepCommand => _addStepCommand ??= new RelayCommand(
        async p => await AddStepAsync(p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _renameStepCommand;
    public ICommand RenameStepCommand => _renameStepCommand ??= new RelayCommand(
        async p =>
        {
            if (p is not (int index, string text)) return;
            await RenameStepAsync(index, text);
        },
        onError: ex => ErrorText = ex.Message);

    private ICommand? _deleteStepCommand;
    public ICommand DeleteStepCommand => _deleteStepCommand ??= new RelayCommand(
        async p => await DeleteStepAsync(p is int i ? i : -1),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _toggleStepCommand;
    public ICommand ToggleStepCommand => _toggleStepCommand ??= new RelayCommand(
        async p => await ToggleStepAsync(p is int i ? i : -1),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _setRemindPresetCommand;
    public ICommand SetRemindPresetCommand => _setRemindPresetCommand ??= new RelayCommand(
        async p => await SetRemindPresetAsync(p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _setRemindInputCommand;
    public ICommand SetRemindInputCommand => _setRemindInputCommand ??= new RelayCommand(
        async p => await SetDateFieldAsync("remind_at", p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _setDuePresetCommand;
    public ICommand SetDuePresetCommand => _setDuePresetCommand ??= new RelayCommand(
        async p => await SetDuePresetAsync(p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _setDueInputCommand;
    public ICommand SetDueInputCommand => _setDueInputCommand ??= new RelayCommand(
        async p => await SetDateFieldAsync("due_at", p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _saveNoteCommand;
    public ICommand SaveNoteCommand => _saveNoteCommand ??= new RelayCommand(
        async p => await SaveNoteAsync(p as string ?? ""),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _addFilesCommand;
    public ICommand AddFilesCommand => _addFilesCommand ??= new RelayCommand(
        async _ => await AddFilesAsync(),
        onError: ex => ErrorText = ex.Message);

    private ICommand? _toggleStarCommand;
    public ICommand ToggleStarCommand => _toggleStarCommand ??= new RelayCommand(
        async _ =>
        {
            if (Host is null || Item is null || !CanStar) return;
            var next = IsImportant ? "跟进" : "督办";
            var written = await Host.Writer.PatchAsync(
                Item.Id, new ItemPatch(new Dictionary<string, object?> { ["priority"] = next }));
            Host.ShowToast(next == "督办" ? "已标为督办" : "已取消督办");
            await Host.RefreshAfterItemWriteAsync(written);
        },
        onError: ex => AppInteraction.Current.Alert("操作失败", ex.Message));

    private ICommand? _clearDueCommand;
    public ICommand ClearDueCommand => _clearDueCommand ??= new RelayCommand(
        async _ => await PatchFieldAsync("due_at", ""),
        onError: ex => AppInteraction.Current.Alert("操作失败", ex.Message));

    private ICommand? _clearRemindCommand;
    public ICommand ClearRemindCommand => _clearRemindCommand ??= new RelayCommand(
        async _ => await PatchFieldAsync("remind_at", ""),
        onError: ex => AppInteraction.Current.Alert("操作失败", ex.Message));

    private ICommand? _deleteCommand;
    public ICommand DeleteCommand => _deleteCommand ??= new RelayCommand(
        async _ =>
        {
            if (Host is null || Item is null) return;
            if (!AppInteraction.Current.Confirm(
                    "确认删除这条？不可撤销，且会同步删除手机端对应记录。",
                    "删除"))
            {
                return;
            }
            await Host.Writer.DeleteAsync(Item.Id);
            Host.ShowToast("已删除");
            RequestClose?.Invoke();
            await Host.RefreshAllAsync();
        },
        onError: ex => AppInteraction.Current.Alert("操作失败", ex.Message));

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
        Raise(nameof(HasSingleNextAction));
        Raise(nameof(SingleNextActionText));
        Raise(nameof(HasAnyStep));
        Raise(nameof(CanAddStep));
        Raise(nameof(AddStepPlaceholder));
        Raise(nameof(CanToggleChecklist));
    }

    /// <summary>
    /// 卷宗页内添加下一步。CR-009：0 条清空；1 条落 next_action；2 条以上落 next_steps。
    /// </summary>
    public async Task AddStepAsync(string text)
    {
        if (Host is null || Item is null || !CanAddStep) return;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return;

        ErrorText = "";
        var entries = CurrentStepEntries();
        entries.Add(new NextStepEntry(trimmed, false, ""));
        var (nextAction, nextSteps) = RepresentSteps(entries);
        var written = await Host.Writer.PatchAsync(
            Item.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["next_action"] = nextAction,
                ["next_steps"] = nextSteps,
            }));
        Host.ShowToast("已添加下一步");
        await Host.RefreshAfterItemWriteAsync(written);
    }

    private List<NextStepEntry> CurrentStepEntries()
    {
        if (HasChecklist)
            return ChecklistSteps.Select(s => new NextStepEntry(s.Text, s.IsDone, s.DoneAt)).ToList();
        if (HasSingleNextAction)
            return [new NextStepEntry(SingleNextActionText, false, "")];
        return [];
    }

    private static (string NextAction, string NextSteps) RepresentSteps(IReadOnlyList<NextStepEntry> entries)
    {
        var kept = entries.Where(e => !string.IsNullOrWhiteSpace(e.Text)).ToList();
        return kept.Count switch
        {
            0 => ("", "[]"),
            1 when !kept[0].Done => (kept[0].Text.Trim(), "[]"),
            _ => ("", NextStepList.SerializeEntries(kept)),
        };
    }

    public async Task RenameStepAsync(int index, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            await DeleteStepAsync(index);
            return;
        }

        var entries = CurrentStepEntries();
        if (index < 0 || index >= entries.Count) return;
        if (string.Equals(entries[index].Text, trimmed, StringComparison.Ordinal)) return;
        entries[index] = entries[index] with { Text = trimmed };
        await WriteStepsAsync(entries, "已保存下一步");
    }

    public async Task DeleteStepAsync(int index)
    {
        var entries = CurrentStepEntries();
        if (index < 0 || index >= entries.Count) return;
        entries.RemoveAt(index);
        await WriteStepsAsync(entries, "已删除下一步");
    }

    public async Task ToggleStepAsync(int index)
    {
        if (Host is null || Item is null || Item.IsClosed) return;
        if (HasChecklist)
        {
            if (index < 0 || index >= ChecklistSteps.Count) return;
            await ToggleChecklistStepAsync(ChecklistSteps[index]);
            return;
        }

        if (!HasSingleNextAction || index != 0) return;
        var entries = new List<NextStepEntry>
        {
            new(SingleNextActionText, true, TimeText.ToIso(TimeText.SiteNow())),
        };
        var written = await WriteStepsAsync(entries, "已完成下一步");
        if (written is null) return;
        AppInteraction.Current.ShowCloseItem(Host, new ItemCardViewModel(written), CloseMode.Normal);
    }

    public async Task SetRemindPresetAsync(string kind)
    {
        if (Host is null || Item is null || !Item.CanSchedule) return;
        var delay = ReminderSchedule.Resolve(kind, TimeText.SiteNow());
        await PatchFieldAsync("remind_at", TimeText.ToIso(delay.At));
        Host.ShowToast($"已设置提醒：{delay.Label}");
    }

    public async Task SetDuePresetAsync(string kind)
    {
        if (Host is null || Item is null || !Item.CanSchedule) return;
        var now = TimeText.SiteNow();
        var at = kind switch
        {
            "today" => new DateTimeOffset(now.Date, TimeText.SiteOffset),
            "tomorrow" => new DateTimeOffset(now.Date.AddDays(1), TimeText.SiteOffset),
            "nextweek" => new DateTimeOffset(now.Date.AddDays(7), TimeText.SiteOffset),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知截止日期档位。"),
        };
        var label = kind switch
        {
            "today" => "今天",
            "tomorrow" => "明天",
            _ => $"{at.Month}月{at.Day}日",
        };
        await PatchFieldAsync("due_at", TimeText.ToIso(at));
        Host.ShowToast($"已设置截止：{label}");
    }

    public async Task SaveNoteAsync(string text)
    {
        if (Host is null || Item is null) return;
        var trimmed = text.Replace("\r\n", "\n").Trim();
        if (trimmed.Length == 0) return;
        if (string.Equals(trimmed, DisplayNote.Trim(), StringComparison.Ordinal)) return;
        ErrorText = "";
        await Host.Writer.AppendTimelineAsync(Item.Id, new TimelineAppendRequest("note", trimmed));
        Host.ShowToast("已保存备注");
        await ReloadAsync(Host.Query);
    }

    public async Task AddFilesAsync()
    {
        if (Host is null || Item is null) return;
        var picked = AppInteraction.Current.PickFiles();
        if (picked.Count == 0) return;

        ErrorText = "";
        var businessDate = string.IsNullOrWhiteSpace(Item.Model.BusinessDate)
            ? TimeText.SiteNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : Item.Model.BusinessDate[..Math.Min(10, Item.Model.BusinessDate.Length)];
        var stored = ItemCardViewModel.ParseJsonArray(Item.Model.Photos).ToList();
        foreach (var source in picked)
        {
            var name = Path.GetFileName(source);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var relative = $"{businessDate}/原图/{Item.Id}/{name}";
            var dest = AppEnvironment.ResolvePhotoPath(relative);
            if (string.IsNullOrWhiteSpace(dest))
            {
                ErrorText = "未配置照片目录，无法添加文件。";
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest, overwrite: true);
            if (!stored.Contains(relative, StringComparer.Ordinal))
                stored.Add(relative);
        }

        var written = await Host.Writer.PatchAsync(
            Item.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["photos"] = System.Text.Json.JsonSerializer.Serialize(stored),
            }));
        Host.ShowToast(stored.Count == 1 ? "已添加文件" : $"已添加 {picked.Count} 个文件");
        await Host.RefreshAfterItemWriteAsync(written);
    }

    private async Task SetDateFieldAsync(string field, string raw)
    {
        if (Host is null || Item is null || !Item.CanSchedule) return;
        var normalized = raw.Trim().Replace('T', ' ');
        if (normalized.Length == 0) return;
        DateTimeOffset? parsed;
        try
        {
            parsed = TimeText.ParseInput(normalized);
        }
        catch (FormatException ex)
        {
            ErrorText = ex.Message;
            return;
        }

        if (parsed is null) return;
        await PatchFieldAsync(field, TimeText.ToIso(parsed.Value));
        Host.ShowToast(field == "due_at" ? "已设置截止日期" : "已设置提醒");
    }

    private async Task<SiteItem?> WriteStepsAsync(IReadOnlyList<NextStepEntry> entries, string toast)
    {
        if (Host is null || Item is null || Item.IsClosed) return null;
        ErrorText = "";
        var (nextAction, nextSteps) = RepresentSteps(entries);
        var written = await Host.Writer.PatchAsync(
            Item.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["next_action"] = nextAction,
                ["next_steps"] = nextSteps,
            }));
        Host.ShowToast(toast);
        await Host.RefreshAfterItemWriteAsync(written);
        return written;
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

    private static string FormatTileDate(string? iso, bool withTime = false)
    {
        var dto = TimeText.Parse(iso);
        if (dto is null) return "";
        var day = DateOnly.FromDateTime(dto.Value.DateTime);
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        var date = day == today ? "今天" : $"{day.Month}月{day.Day}日";
        if (!withTime && dto.Value.TimeOfDay == TimeSpan.Zero) return date;
        if (withTime || dto.Value.TimeOfDay > TimeSpan.Zero)
            return $"{date} {dto.Value:HH:mm}";
        return date;
    }

    private static string StripTitle(string? text, string title)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var raw = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var nl = raw.IndexOf('\n');
        var first = (nl < 0 ? raw : raw[..nl]).Trim();
        if (first == title.Trim())
            return nl < 0 ? "" : raw[(nl + 1)..].Trim();
        return text;
    }

    private async Task PatchFieldAsync(string field, string value)
    {
        if (Host is null || Item is null) return;
        var written = await Host.Writer.PatchAsync(
            Item.Id, new ItemPatch(new Dictionary<string, object?> { [field] = value }));
        await Host.RefreshAfterItemWriteAsync(written);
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

            if (markingDone && NextStepList.IncompleteCount(written.NextSteps) == 0)
            {
                AppInteraction.Current.ShowCloseItem(Host, new ItemCardViewModel(written), CloseMode.Normal);
            }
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
        Raise(nameof(DisplayNote));
        Raise(nameof(HasNote));
    }

    /// <summary>时间线动作词表（02 数据字典）；未知值原样显示。</summary>
    private static string ActionLabel(string action) => action switch
    {
        "create" => "创建",
        "append_text" => "补充说明",
        "append_photo" => "追加照片",
        "status" => "状态变更",
        "due" => "时间调整",
        "promote" => "转为待办",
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
