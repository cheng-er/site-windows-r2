using System.Collections.ObjectModel;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「确认入账（待补全）」补全面板 VM（WPF 无关）。
/// 被「确认入账」弹窗与卷宗抽屉共用：抽屉用时不传 dismiss。
/// 缺失口径（CR-009）：现场问题缺 分类|部位|下一步，工作任务缺 截止|下一步；
/// 下一步由 next_action（单条）或 next_steps（分条）任一承载。
/// </summary>
public sealed class CompletionPanelViewModel : ViewModelBase
{
    private static readonly IReadOnlyList<string> AllowedCategories = ItemTypeSemantics.IssueCategories;
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool>? _dismiss;

    public CompletionPanelViewModel(
        IWriteHost host,
        ItemCardViewModel card,
        Action<bool>? dismiss = null,
        AiPrefillSuggestion? suggestion = null,
        string title = "确认入账（待补全）")
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        Title = title;
        var model = card.Model;

        IsSiteIssue = card.IsSiteIssue;
        IsWorkTask = card.IsWorkTask;
        CanSchedule = card.CanSchedule;
        Subtitle = DialogText.FirstLine(model.Text);

        // 预填（05 界面规格）：分类空则默认「安全」；时间转录入格式 yyyy-MM-dd HH:mm
        _selectedCategory = IsSiteIssue && string.IsNullOrWhiteSpace(model.Category)
            ? NormalizeSuggestedCategory(suggestion?.Category)
            : model.Category;
        _siteArea = FirstNotBlank(model.SiteArea, suggestion?.SiteArea);
        _dueAtText = FormatInput(FirstNotBlank(model.DueAt, CanSchedule ? suggestion?.DueAt : null));
        _remindAtText = FormatInput(FirstNotBlank(model.RemindAt, CanSchedule ? suggestion?.RemindAt : null));
        _linkedNode = FirstNotBlank(model.LinkedNode, suggestion?.LinkedNode);

        // CR-009：已有分条完整带回并保留完成态；旧单条则以一行编辑器呈现。
        foreach (var step in NextStepList.Parse(model.NextSteps))
            Steps.Add(NewStep(step.Text, step.Done, step.DoneAt));
        if (Steps.Count == 0) Steps.Add(NewStep(FirstNotBlank(model.NextAction, suggestion?.NextAction)));

        HasSuggestion = suggestion is not null && HasSuggestionValue(model, suggestion);
        SuggestionSourceLabel = suggestion?.Source == "ai" ? "AI 建议" : "规则建议";

        MissingText = ComputeMissing(model);

        SaveCommand = new RelayCommand(async _ =>
        {
            // 下一步留空 → 软提醒（CR-009：单条 / 分条都为空才触发），不硬拦。
            var next = BuildNextRepresentation();
            if (!NextStepList.HasAnyNext(next.NextAction, next.NextSteps)) IsSoftWarning = true;
            else await SubmitAsync();
        });
        SoftConfirmCommand = new RelayCommand(async _ => await SubmitAsync());
        SoftBackCommand = new RelayCommand(_ => IsSoftWarning = false);
        AddStepCommand = new RelayCommand(_ => Steps.Add(NewStep()));
    }

    public IReadOnlyList<string> Categories { get; } = AllowedCategories;

    public bool IsSiteIssue { get; }
    public bool IsWorkTask { get; }
    public bool CanSchedule { get; }

    /// <summary>弹窗标题。</summary>
    public string Title { get; }

    /// <summary>弹窗副标题用：事项首行（抽屉忽略此属性）。</summary>
    public string Subtitle { get; }

    /// <summary>缺失字段中文名（按模型原值一次性计算，如「缺：截止、下一步动作」；无缺失为空串）。</summary>
    public string MissingText { get; }

    public bool HasSuggestion { get; }
    public string SuggestionSourceLabel { get; }

    private string _selectedCategory;
    public string SelectedCategory
    {
        get => _selectedCategory;
        set => Set(ref _selectedCategory, value);
    }

    private string _siteArea;
    public string SiteArea
    {
        get => _siteArea;
        set => Set(ref _siteArea, value);
    }

    /// <summary>分条编辑器（单条也使用同一输入控件，保存时回落到 next_action）。</summary>
    public ObservableCollection<NextStepInputViewModel> Steps { get; } = [];

    private NextStepInputViewModel NewStep(string text = "", bool done = false, string doneAt = "") =>
        new(text, done, doneAt, MoveStepUp, MoveStepDown, RemoveStep);

    private void MoveStepUp(NextStepInputViewModel row)
    {
        var index = Steps.IndexOf(row);
        if (index > 0) Steps.Move(index, index - 1);
    }

    private void MoveStepDown(NextStepInputViewModel row)
    {
        var index = Steps.IndexOf(row);
        if (index >= 0 && index < Steps.Count - 1) Steps.Move(index, index + 1);
    }

    private void RemoveStep(NextStepInputViewModel row) => Steps.Remove(row);

    private string _dueAtText;
    public string DueAtText
    {
        get => _dueAtText;
        set => Set(ref _dueAtText, value);
    }

    private string _remindAtText;
    public string RemindAtText
    {
        get => _remindAtText;
        set => Set(ref _remindAtText, value);
    }

    private string _linkedNode;
    public string LinkedNode
    {
        get => _linkedNode;
        set => Set(ref _linkedNode, value);
    }

    private bool _isSoftWarning;
    /// <summary>软提醒态：下一步未填，黄条 + 仍要入账/返回补写。</summary>
    public bool IsSoftWarning
    {
        get => _isSoftWarning;
        private set => Set(ref _isSoftWarning, value);
    }

    private string _errorText = "";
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
            if (Set(ref _isBusy, value)) Raise(nameof(IsIdle));
        }
    }

    /// <summary>「确认入账」可用态（RelayCommand 的 CanExecuteChanged 为空实现，IsEnabled 绑这个）。</summary>
    public bool IsIdle => !IsBusy;

    public ICommand SaveCommand { get; }
    public ICommand SoftConfirmCommand { get; }
    public ICommand SoftBackCommand { get; }
    public ICommand AddStepCommand { get; }

    /// <summary>入账提交：普通字段仅补非空值；分条的增删改会完整写回 next_steps。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";
        var model = _card.Model;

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
            IsSoftWarning = false;
            return false;
        }

        var next = BuildNextRepresentation();

        // 收集与库内原值不同的字段（04§四 PATCH 白名单键名）。
        // 下一步允许清空，以落实分条的删除与「仍要入账」软提醒。
        var fields = new Dictionary<string, object?>();
        if (IsSiteIssue && SelectedCategory != model.Category)
            fields["category"] = SelectedCategory;
        if (!string.IsNullOrWhiteSpace(SiteArea) && SiteArea.Trim() != model.SiteArea)
            fields["site_area"] = SiteArea.Trim();
        if (CanSchedule && !string.Equals(next.NextAction, model.NextAction, StringComparison.Ordinal))
            fields["next_action"] = next.NextAction;
        if (CanSchedule && !string.Equals(next.NextSteps, model.NextSteps, StringComparison.Ordinal))
            fields["next_steps"] = next.NextSteps;
        if (CanSchedule && due is { } d && DueAtText.Trim() != FormatInput(model.DueAt))
            fields["due_at"] = TimeText.ToIso(d);
        if (CanSchedule && remind is { } r && RemindAtText.Trim() != FormatInput(model.RemindAt))
            fields["remind_at"] = TimeText.ToIso(r);
        if (!string.IsNullOrWhiteSpace(LinkedNode) && LinkedNode.Trim() != model.LinkedNode)
            fields["linked_node"] = LinkedNode.Trim();

        if (fields.Count == 0)
        {
            ErrorText = "没有需要保存的变更";
            IsSoftWarning = false;
            return false;
        }

        IsBusy = true;
        try
        {
            await _host.Writer.PatchAsync(_card.Id, new ItemPatch(fields));
            _host.ShowToast("已入账");
            await _host.RefreshAllAsync();
            _dismiss?.Invoke(true);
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
            IsSoftWarning = false;
        }
    }

    /// <summary>库内 ISO → 录入框格式（yyyy-MM-dd HH:mm）；无法解析按无值处理。</summary>
    private static string FormatInput(string? iso) =>
        TimeText.Parse(iso) is { } dto ? dto.ToString("yyyy-MM-dd HH:mm") : "";

    private static string FirstNotBlank(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : second ?? "";

    private static string NormalizeSuggestedCategory(string? category) =>
        AllowedCategories.Contains(category, StringComparer.Ordinal) ? category! : "安全";

    private static bool HasSuggestionValue(SiteItem model, AiPrefillSuggestion suggestion) =>
        (ItemTypeSemantics.IsSiteIssue(model) && string.IsNullOrWhiteSpace(model.Category) &&
         AllowedCategories.Contains(suggestion.Category, StringComparer.Ordinal)) ||
        (string.IsNullOrWhiteSpace(model.SiteArea) && !string.IsNullOrWhiteSpace(suggestion.SiteArea)) ||
        (string.IsNullOrWhiteSpace(model.LinkedNode) && !string.IsNullOrWhiteSpace(suggestion.LinkedNode)) ||
        (NextStepList.MissingNext(model.NextAction, model.NextSteps, isClosed: false) && !string.IsNullOrWhiteSpace(suggestion.NextAction)) ||
        (ItemTypeSemantics.CanSchedule(model) && string.IsNullOrWhiteSpace(model.DueAt) && !string.IsNullOrWhiteSpace(suggestion.DueAt)) ||
        (ItemTypeSemantics.CanSchedule(model) && string.IsNullOrWhiteSpace(model.RemindAt) && !string.IsNullOrWhiteSpace(suggestion.RemindAt));

    private string ComputeMissing(SiteItem model)
    {
        var names = new List<string>();
        if (IsSiteIssue)
        {
            if (string.IsNullOrWhiteSpace(model.Category)) names.Add("分类");
            if (string.IsNullOrWhiteSpace(model.SiteArea)) names.Add("部位");
            if (NextStepList.MissingNext(model.NextAction, model.NextSteps, isClosed: false)) names.Add("下一步动作");
        }
        else if (IsWorkTask)
        {
            if (string.IsNullOrWhiteSpace(model.DueAt)) names.Add("截止");
            if (NextStepList.MissingNext(model.NextAction, model.NextSteps, isClosed: false)) names.Add("下一步动作");
        }
        return names.Count == 0 ? "" : $"缺：{string.Join("、", names)}";
    }

    /// <summary>CR-009 存储分档：0 条清空；1 条保持旧 next_action；2 条以上使用 next_steps。</summary>
    private (string NextAction, string NextSteps) BuildNextRepresentation()
    {
        var entries = Steps
            .Select(s => s.ToEntry())
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .ToList();

        return entries.Count switch
        {
            0 => ("", "[]"),
            1 => (entries[0].Text.Trim(), "[]"),
            _ => ("", NextStepList.SerializeEntries(entries)),
        };
    }
}
