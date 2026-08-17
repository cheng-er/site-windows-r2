using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「新建事项」弹窗 VM（WPF 无关，可被无界面 harness 直接驱动）。
/// 校验口径（02§四）：Core 是最终裁判，这里只做体验预校验（内容必填、时间可解析）。
/// 现场事实和工作记录不带 status/due/remind/priority 等待办字段，只带内容/部位/关联节点/标签。
/// </summary>
public sealed class NewItemDialogViewModel : ViewModelBase, IDisposable
{
    private readonly IWriteHost _host;
    private readonly Action<bool> _dismiss;
    private CancellationTokenSource? _sniffDebounce;
    private AiSniffSuggestion? _sniffSuggestion;

    public NewItemDialogViewModel(IWriteHost host, Action<bool> dismiss, NewItemPrefill? prefill = null)
    {
        _host = host;
        _dismiss = dismiss;
        SelectTypeCommand = new RelayCommand(p =>
        {
            if (p is string t) SelectedType = t;
        });
        SubmitCommand = new RelayCommand(async _ => await SubmitAsync());
        CancelCommand = new RelayCommand(_ => _dismiss(false));
        AddStepCommand = new RelayCommand(_ => Steps.Add(NewStep()));
        ApplySniffCommand = new RelayCommand(_ => ApplySniff());
        Steps.Add(NewStep()); // 初始一行空行
        if (prefill is not null) ApplyPrefill(prefill);
    }

    public IReadOnlyList<string> Categories { get; } = ["安全", "质量", "进度", "协调"];
    public IReadOnlyList<string> Severities { get; } = ["一般", "较大", "重大"];
    public IReadOnlyList<string> Priorities { get; } = ["督办", "跟进", "记录"];

    private string _selectedType = ItemTypeSemantics.SiteIssue;
    /// <summary>共同五类型；仍兼容 issue/task/note 形式的旧预设。</summary>
    public string SelectedType
    {
        get => _selectedType;
        set
        {
            var canonicalType = ItemTypeSemantics.NormalizeType(value);
            if (!ItemTypeSemantics.TypeChoices.Any(choice => choice.CanonicalType == canonicalType)) return;
            if (Set(ref _selectedType, canonicalType))
            {
                Raise(nameof(IsDailyReminder));
                Raise(nameof(IsSiteFact));
                Raise(nameof(IsSiteIssue));
                Raise(nameof(IsWorkTask));
                Raise(nameof(IsWorkNote));
                Raise(nameof(CanSchedule));
                Raise(nameof(CanClose));
                Raise(nameof(CanPromote));
                Raise(nameof(ShowDueHint));
                Raise(nameof(CanSubmit));
            }
        }
    }

    // Explicit five-type bindings.
    public bool IsDailyReminder
    {
        get => SelectedType == ItemTypeSemantics.DailyReminder;
        set { if (value) SelectedType = ItemTypeSemantics.DailyReminder; }
    }

    public bool IsSiteFact
    {
        get => SelectedType == ItemTypeSemantics.SiteFact;
        set { if (value) SelectedType = ItemTypeSemantics.SiteFact; }
    }

    public bool IsSiteIssue
    {
        get => SelectedType == ItemTypeSemantics.SiteIssue;
        set { if (value) SelectedType = ItemTypeSemantics.SiteIssue; }
    }

    public bool IsWorkTask
    {
        get => SelectedType == ItemTypeSemantics.WorkTask;
        set { if (value) SelectedType = ItemTypeSemantics.WorkTask; }
    }

    public bool IsWorkNote
    {
        get => SelectedType == ItemTypeSemantics.WorkNote;
        set { if (value) SelectedType = ItemTypeSemantics.WorkNote; }
    }

    public bool CanSchedule => ItemTypeSemantics.IsTodo(SelectedType);
    public bool CanClose => CanSchedule;
    public bool CanPromote => SelectedType is ItemTypeSemantics.SiteFact or ItemTypeSemantics.WorkNote;

    private string _text = "";
    public string Text
    {
        get => _text;
        set
        {
            if (Set(ref _text, value))
            {
                Raise(nameof(CanSubmit));
                ScheduleSniff(value);
            }
        }
    }

    private string _selectedCategory = "安全";
    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (Set(ref _selectedCategory, value)) Raise(nameof(CanSubmit));
        }
    }

    private string _selectedSeverity = "一般";
    public string SelectedSeverity
    {
        get => _selectedSeverity;
        set => Set(ref _selectedSeverity, value);
    }

    private string _selectedPriority = "跟进";
    public string SelectedPriority
    {
        get => _selectedPriority;
        set => Set(ref _selectedPriority, value);
    }

    private string _siteArea = "";
    public string SiteArea
    {
        get => _siteArea;
        set => Set(ref _siteArea, value);
    }

    private string _linkedNode = "";
    public string LinkedNode
    {
        get => _linkedNode;
        set => Set(ref _linkedNode, value);
    }

    private string _tagsText = "";
    /// <summary>标签录入框原文（逗号/分号/顿号/空格分隔）。</summary>
    public string TagsText
    {
        get => _tagsText;
        set => Set(ref _tagsText, value);
    }

    /// <summary>下一步分条（CR-009 输入侧）：初始一行空行；提交时去空白，0/1/≥2 条分档处理。</summary>
    public ObservableCollection<NextStepInputViewModel> Steps { get; } = [];

    private NextStepInputViewModel NewStep(string text = "", bool done = false, string doneAt = "") =>
        new(text, done, doneAt, MoveStepUp, MoveStepDown, RemoveStep);

    private void MoveStepUp(NextStepInputViewModel row)
    {
        var i = Steps.IndexOf(row);
        if (i > 0) Steps.Move(i, i - 1);
    }

    private void MoveStepDown(NextStepInputViewModel row)
    {
        var i = Steps.IndexOf(row);
        if (i >= 0 && i < Steps.Count - 1) Steps.Move(i, i + 1);
    }

    private void RemoveStep(NextStepInputViewModel row) => Steps.Remove(row);

    private string _dueAtText = "";
    public string DueAtText
    {
        get => _dueAtText;
        set
        {
            if (Set(ref _dueAtText, value)) Raise(nameof(ShowDueHint));
        }
    }

    private string _remindAtText = "";
    public string RemindAtText
    {
        get => _remindAtText;
        set => Set(ref _remindAtText, value);
    }

    /// <summary>工作任务截止留空 → 待补全提示条。</summary>
    public bool ShowDueHint => IsWorkTask && string.IsNullOrWhiteSpace(DueAtText);

    private int _prefillGeneration;
    public int PrefillGeneration
    {
        get => _prefillGeneration;
        private set => Set(ref _prefillGeneration, value);
    }

    private bool _hasSniffSuggestion;
    public bool HasSniffSuggestion
    {
        get => _hasSniffSuggestion;
        private set => Set(ref _hasSniffSuggestion, value);
    }

    private string _sniffText = "";
    public string SniffText { get => _sniffText; private set => Set(ref _sniffText, value); }

    private string _sniffSourceLabel = "规则建议";
    public string SniffSourceLabel { get => _sniffSourceLabel; private set => Set(ref _sniffSourceLabel, value); }

    private string _errorText = "";
    /// <summary>写失败 / 预校验失败原样消息（红条展示，不关弹窗）。</summary>
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(CanSubmit));
                Raise(nameof(IsIdle));
            }
        }
    }

    /// <summary>取消钮可用态（IsEnabled 需 bool，不能复用 Visibility 转换器）。</summary>
    public bool IsIdle => !IsBusy;

    public bool CanSubmit => !IsBusy &&
                             !string.IsNullOrWhiteSpace(Text) &&
                             (!IsSiteIssue || !string.IsNullOrWhiteSpace(SelectedCategory));

    public ICommand SelectTypeCommand { get; }
    public ICommand SubmitCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand AddStepCommand { get; }
    public ICommand ApplySniffCommand { get; }

    private void ApplyPrefill(NewItemPrefill prefill)
    {
        SelectedType = string.IsNullOrWhiteSpace(prefill.CanonicalType)
            ? prefill.ItemType
            : prefill.CanonicalType;
        Text = prefill.Text;
        DueAtText = FormatInput(prefill.DueAt);
        RemindAtText = FormatInput(prefill.RemindAt);
        SiteArea = prefill.SiteArea;
        LinkedNode = prefill.LinkedNode;
        if (!string.IsNullOrWhiteSpace(prefill.NextAction)) Steps[0].Text = prefill.NextAction;
    }

    private void ScheduleSniff(string text)
    {
        _sniffDebounce?.Cancel();
        _sniffDebounce?.Dispose();
        _sniffDebounce = null;
        HasSniffSuggestion = false;
        _sniffSuggestion = null;
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < 3) return;

        var cts = new CancellationTokenSource();
        _sniffDebounce = cts;
        _ = RunSniffAsync(text, cts.Token);
    }

    private async Task RunSniffAsync(string sourceText, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            var suggestion = await _host.SniffAsync(sourceText, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !string.Equals(sourceText, Text, StringComparison.Ordinal)) return;
            if (string.IsNullOrWhiteSpace(suggestion.DueAt) &&
                string.IsNullOrWhiteSpace(suggestion.RemindAt) &&
                suggestion.LeadDays is null &&
                !suggestion.SuspectedRecurrence) return;

            _sniffSuggestion = suggestion;
            SniffSourceLabel = suggestion.Source == "ai" ? "AI 建议" : "规则建议";
            SniffText = DescribeSniff(suggestion);
            HasSniffSuggestion = true;
        }
        catch (OperationCanceledException)
        {
            // 用户继续输入：旧建议自然失效。
        }
        catch
        {
            // 嗅探是非阻塞建议；失败不打断录入，也不伪装为成功。
            HasSniffSuggestion = false;
        }
    }

    private void ApplySniff()
    {
        if (_sniffSuggestion is null) return;
        if (!string.IsNullOrWhiteSpace(_sniffSuggestion.DueAt))
            DueAtText = FormatInput(_sniffSuggestion.DueAt);
        // CR-098：任务 / 问题的「提醒」输入框已隐藏，只有「日常提醒」还显示。
        // 不能往看不见的框里填值——否则用户会收到自己从没设过的提醒。
        if (IsDailyReminder && !string.IsNullOrWhiteSpace(_sniffSuggestion.RemindAt))
            RemindAtText = FormatInput(_sniffSuggestion.RemindAt);
        HasSniffSuggestion = false;
        PrefillGeneration++;
    }

    private static string DescribeSniff(AiSniffSuggestion suggestion)
    {
        var parts = new List<string>();
        if (TimeText.Parse(suggestion.DueAt) is { } due)
        {
            var day = DateOnly.FromDateTime(due.DateTime);
            parts.Add($"周{TimeText.Weekday(day)} {due:HH:mm} 截止");
        }
        if (suggestion.LeadDays is { } lead)
            parts.Add($"提前 {lead} 天提醒");
        else if (TimeText.Parse(suggestion.RemindAt) is { } remind)
            parts.Add($"{remind:M月d日 HH:mm} 提醒");
        if (suggestion.SuspectedRecurrence && !string.IsNullOrWhiteSpace(suggestion.RecurrenceRule))
            parts.Add($"疑似{RecurrenceViewModel.DescribeRule(suggestion.RecurrenceRule)}");
        return "识别到：" + string.Join(" · ", parts);
    }

    private static string FormatInput(string? raw) => TimeText.Parse(raw) is { } value
        ? value.ToString("yyyy-MM-dd HH:mm")
        : "";

    /// <summary>创建提交：成功 toast + 全量刷新 + 关弹窗；失败红条原样显示。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";

        DateTimeOffset? due;
        DateTimeOffset? remind;
        try
        {
            due = CanSchedule ? TimeText.ParseInput(DueAtText) : null;
            remind = CanSchedule ? TimeText.ParseInput(RemindAtText) : null;
        }
        catch (FormatException ex)
        {
            ErrorText = ex.Message;
            return false;
        }

        IsBusy = true;
        try
        {
            var tags = TagsText
                .Split([',', '，', ';', '；', '、', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var stepTexts = Steps
                .Select(s => s.Text.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            if (IsSiteIssue && string.IsNullOrWhiteSpace(SelectedCategory))
            {
                ErrorText = "现场问题必须选择分类";
                return false;
            }

            var draft = new ItemDraft
            {
                CanonicalType = SelectedType,
                ItemType = ItemTypeSemantics.LegacyTypeProjection(SelectedType),
                Text = Text.Trim(),
                SiteArea = SiteArea.Trim(),
                LinkedNode = LinkedNode.Trim(),
                Tags = JsonSerializer.Serialize(tags),
            };
            // Only shared todo types own lifecycle/scheduling/management fields.
            if (CanSchedule)
            {
                draft = draft with
                {
                    CanonicalStatus = ItemTypeSemantics.Open,
                    Status = ItemTypeSemantics.LegacyStatusProjection(ItemTypeSemantics.Open),
                    Priority = SelectedPriority,
                    // CR-009 兼容分档：仅一条时沿用 next_action；两条及以上在创建后写 next_steps。
                    NextAction = stepTexts.Count == 1 ? stepTexts[0] : "",
                    DueAt = due is { } d ? TimeText.ToIso(d) : "",
                    RemindAt = remind is { } r ? TimeText.ToIso(r) : "",
                    Category = IsSiteIssue ? SelectedCategory : "",
                    Severity = IsSiteIssue ? SelectedSeverity : "",
                };
            }

            var created = await _host.Writer.CreateAsync(draft);
            if (CanSchedule && stepTexts.Count >= 2)
            {
                await _host.Writer.PatchAsync(created.Id, new ItemPatch(new Dictionary<string, object?>
                {
                    ["next_steps"] = NextStepList.Serialize(stepTexts),
                }));
            }
            _host.ShowToast($"已创建·{TypeLabel}");
            await _host.RefreshAllAsync();
            _dismiss(true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string TypeLabel => ItemTypeSemantics.TypeLabel(SelectedType);

    public void Dispose()
    {
        _sniffDebounce?.Cancel();
        _sniffDebounce?.Dispose();
        _sniffDebounce = null;
    }
}
