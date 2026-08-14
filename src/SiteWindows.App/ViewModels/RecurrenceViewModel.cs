using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

public sealed class RecurrenceRowViewModel : ViewModelBase
{
    private readonly RecurrenceViewModel _owner;

    public RecurrenceRowViewModel(Recurrence model, RecurrenceViewModel owner)
    {
        Model = model;
        _owner = owner;
        EditCommand = new RelayCommand(_ => owner.BeginEdit(Model));
        DeleteCommand = new RelayCommand(async _ => await owner.DeleteAsync(Model));
        ToggleCommand = new RelayCommand(async _ => await owner.ToggleAsync(Model));
    }

    public Recurrence Model { get; private set; }
    public string Name => RecurrenceViewModel.TemplateText(Model.Template);
    public string RhythmText => RecurrenceViewModel.DescribeRule(Model.Rule);
    public string LeadText => Model.LeadDays == 0 ? "当天提醒" : $"提前 {Model.LeadDays} 天";
    public string NextDueText => TimeText.Parse(Model.NextDue) is { } due
        ? due.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
        : "—";
    public bool IsEnabled => Model.Enabled == 1;
    public string EnabledText => IsEnabled ? "已启用" : "已停用";
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ToggleCommand { get; }

    public void Replace(Recurrence value)
    {
        Model = value;
        Raise(nameof(Name));
        Raise(nameof(RhythmText));
        Raise(nameof(LeadText));
        Raise(nameof(NextDueText));
        Raise(nameof(IsEnabled));
        Raise(nameof(EnabledText));
    }
}

/// <summary>U8 周期规则：所有 CRUD 与结算均只消费 Core IRecurrenceService。</summary>
public sealed class RecurrenceViewModel : ViewModelBase
{
    private const string Weekly = "每周某天";
    private const string MonthlyDay = "每月某日";
    private const string MonthlyLastWeekday = "每月最后一个周几";
    private static readonly string[] DayCodes = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];
    private static readonly string[] DayLabels = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    private readonly IWriteHost _host;
    private readonly IRecurrenceService _service;
    private bool _suggestionLoaded;
    private bool _suggestionLoading;
    private bool _suggestionDismissed;
    private AiRecurrenceSuggestion? _suggestion;
    private string? _editingId;
    private string? _editingTemplate;

    public RecurrenceViewModel(IWriteHost host, IRecurrenceService service)
    {
        _host = host;
        _service = service;
        RhythmKinds = [Weekly, MonthlyDay, MonthlyLastWeekday];
        _rhythmKind = Weekly;
        RebuildParameters();
        NewCommand = new RelayCommand(_ => BeginNew());
        SaveCommand = new RelayCommand(async _ => await SaveAsync());
        CancelCommand = new RelayCommand(_ => IsFormVisible = false);
        AcceptSuggestionCommand = new RelayCommand(_ => AcceptSuggestion());
        IgnoreSuggestionCommand = new RelayCommand(_ => IgnoreSuggestion());
    }

    public ObservableCollection<RecurrenceRowViewModel> Rows { get; } = [];
    public IReadOnlyList<string> RhythmKinds { get; }
    public ObservableCollection<string> RhythmParameters { get; } = [];
    public ICommand NewCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand AcceptSuggestionCommand { get; }
    public ICommand IgnoreSuggestionCommand { get; }

    /// <summary>表单关闭（保存成功或取消）后触发；宿主可据此刷新列表。</summary>
    public event Action? FormClosed;

    private bool _isFormVisible;
    public bool IsFormVisible { get => _isFormVisible; private set => Set(ref _isFormVisible, value); }

    private string _formTitle = "新建周期规则";
    public string FormTitle { get => _formTitle; private set => Set(ref _formTitle, value); }

    private string _content = "";
    public string Content { get => _content; set => Set(ref _content, value); }

    private string _rhythmKind;
    public string RhythmKind
    {
        get => _rhythmKind;
        set
        {
            if (!Set(ref _rhythmKind, value)) return;
            RebuildParameters();
        }
    }

    private string _rhythmParameter = "";
    public string RhythmParameter { get => _rhythmParameter; set => Set(ref _rhythmParameter, value); }

    private string _dueAtText = "";
    public string DueAtText { get => _dueAtText; set => Set(ref _dueAtText, value); }

    private string _leadDaysText = "0";
    public string LeadDaysText { get => _leadDaysText; set => Set(ref _leadDaysText, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set => Set(ref _errorText, value); }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) Raise(nameof(IsIdle));
        }
    }
    public bool IsIdle => !IsBusy;

    private string _suggestionText = "";
    public string SuggestionText { get => _suggestionText; private set => Set(ref _suggestionText, value); }

    private string _suggestionSourceLabel = "AI 疑似周期建议";
    public string SuggestionSourceLabel
    {
        get => _suggestionSourceLabel;
        private set => Set(ref _suggestionSourceLabel, value);
    }

    private bool _hasSuggestion;
    public bool HasSuggestion { get => _hasSuggestion; private set => Set(ref _hasSuggestion, value); }

    public async Task LoadAsync(
        CancellationToken cancellationToken = default,
        bool includeSuggestion = true)
    {
        try
        {
            var rules = await _service.GetAllAsync(cancellationToken);
            Rows.Clear();
            foreach (var rule in rules.OrderBy(rule => rule.NextDue, StringComparer.Ordinal))
                Rows.Add(new RecurrenceRowViewModel(rule, this));
            ErrorText = "";
            if (includeSuggestion && !_suggestionLoaded && !_suggestionDismissed)
                await LoadSuggestionAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"周期规则读取失败：{ex.Message}";
        }
    }

    public async Task LoadSuggestionIfNeededAsync(CancellationToken cancellationToken)
    {
        if (!_suggestionLoaded && !_suggestionDismissed && !_suggestionLoading)
            await LoadSuggestionAsync(cancellationToken);
    }

    public void ResetSuggestion()
    {
        if (_suggestionDismissed) return;
        _suggestionLoaded = false;
        _suggestion = null;
        HasSuggestion = false;
        if (ErrorText.StartsWith("周期建议暂不可用：", StringComparison.Ordinal)) ErrorText = "";
    }

    public void BeginEdit(Recurrence recurrence)
    {
        _editingId = recurrence.Id;
        _editingTemplate = recurrence.Template;
        FormTitle = "编辑周期规则";
        Content = TemplateText(recurrence.Template);
        ApplyRule(recurrence.Rule);
        DueAtText = TimeText.Parse(recurrence.NextDue)?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
        LeadDaysText = recurrence.LeadDays.ToString(CultureInfo.InvariantCulture);
        ErrorText = "";
        IsFormVisible = true;
    }

    public async Task ToggleAsync(Recurrence recurrence)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var changed = await _service.SetEnabledAsync(recurrence.Id, recurrence.Enabled != 1);
            Rows.First(row => row.Model.Id == recurrence.Id).Replace(changed);
            _host.ShowToast(changed.Enabled == 1 ? "周期规则已启用" : "周期规则已停用");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task DeleteAsync(Recurrence recurrence)
    {
        var answer = AppInteraction.Current.Confirm(
            $"删除周期规则{TemplateText(recurrence.Template)}吗？\n由它生成的事项不会删除。",
            "删除周期规则");
        if (!answer) return;

        try
        {
            await _service.DeleteAsync(recurrence.Id);
            var row = Rows.FirstOrDefault(candidate => candidate.Model.Id == recurrence.Id);
            if (row is not null) Rows.Remove(row);
            _host.ShowToast("周期规则已删除");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
    }

    private void BeginNew()
    {
        _editingId = null;
        _editingTemplate = null;
        FormTitle = "新建周期规则";
        Content = "";
        RhythmKind = Weekly;
        RhythmParameter = DayLabels[(int)TimeText.SiteNow().DayOfWeek];
        DueAtText = TimeText.SiteNow().AddDays(7).ToString("yyyy-MM-dd 17:00", CultureInfo.InvariantCulture);
        LeadDaysText = "0";
        ErrorText = "";
        IsFormVisible = true;
    }

    private async Task SaveAsync()
    {
        if (IsBusy) return;
        ErrorText = "";
        if (string.IsNullOrWhiteSpace(Content))
        {
            ErrorText = "请填写周期任务内容。";
            return;
        }
        if (!int.TryParse(LeadDaysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var leadDays) || leadDays < 0)
        {
            ErrorText = "提前天数须为大于等于 0 的整数。";
            return;
        }

        DateTimeOffset? due;
        try
        {
            due = TimeText.ParseInput(DueAtText);
        }
        catch (FormatException ex)
        {
            ErrorText = ex.Message;
            return;
        }
        if (due is null)
        {
            ErrorText = "请填写下一次到期时刻。";
            return;
        }
        if (!RhythmParameters.Contains(RhythmParameter))
        {
            ErrorText = "请选择有效的节奏参数。";
            return;
        }

        var template = BuildTemplate(_editingTemplate, Content.Trim());
        var rule = BuildRule();
        IsBusy = true;
        try
        {
            if (_editingId is null)
            {
                await _service.CreateAsync(new RecurrenceDraft
                {
                    Enabled = true,
                    Template = template,
                    Rule = rule,
                    LeadDays = leadDays,
                    NextDue = TimeText.ToIso(due.Value),
                });
                _host.ShowToast("周期规则已创建");
            }
            else
            {
                await _service.UpdateAsync(_editingId, new RecurrenceUpdate
                {
                    Template = template,
                    Rule = rule,
                    LeadDays = leadDays,
                    NextDue = TimeText.ToIso(due.Value),
                });
                _host.ShowToast("周期规则已更新");
            }
            IsFormVisible = false;
            FormClosed?.Invoke();
            await LoadAsync(CancellationToken.None, includeSuggestion: false);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadSuggestionAsync(CancellationToken cancellationToken)
    {
        if (_suggestionLoading) return;
        _suggestionLoading = true;
        try
        {
            var recent = (await _host.Query.GetAllAsync(cancellationToken))
                .Where(ItemTypeSemantics.IsWorkTask)
                .OrderByDescending(item => item.CreatedAt, StringComparer.Ordinal)
                .Take(80)
                .Select(item => new RecentTaskSummary(
                    item.Text,
                    item.DueAt,
                    ItemTypeSemantics.EffectiveCanonicalStatus(item)))
                .ToList();
            var suggestions = await _host.SuggestRecurrenceAsync(recent, cancellationToken);
            _suggestion = suggestions.FirstOrDefault();
            if (_suggestion is null) return;
            _suggestionLoaded = true;
            SuggestionSourceLabel = _suggestion.Source == "ai" ? "AI 疑似周期建议" : "规则疑似周期建议";
            SuggestionText = $"{TemplateText(_suggestion.Template)} · {DescribeRule(_suggestion.Rule)} · {_suggestion.Reason}";
            HasSuggestion = true;
            if (ErrorText.StartsWith("周期建议暂不可用：", StringComparison.Ordinal)) ErrorText = "";
        }
        catch (Exception ex)
        {
            ErrorText = $"周期建议暂不可用：{ex.Message}";
        }
        finally
        {
            _suggestionLoading = false;
        }
    }

    private void AcceptSuggestion()
    {
        if (_suggestion is null) return;
        BeginNew();
        Content = TemplateText(_suggestion.Template);
        ApplyRule(_suggestion.Rule);
        LeadDaysText = Math.Max(0, _suggestion.LeadDays).ToString(CultureInfo.InvariantCulture);
        HasSuggestion = false;
    }

    private void IgnoreSuggestion()
    {
        _suggestionDismissed = true;
        HasSuggestion = false;
    }

    private void ApplyRule(string rule)
    {
        if (rule.StartsWith("weekly:", StringComparison.Ordinal))
        {
            RhythmKind = Weekly;
            RhythmParameter = LabelForDay(rule[7..]);
        }
        else if (rule.StartsWith("monthly:last-", StringComparison.Ordinal))
        {
            RhythmKind = MonthlyLastWeekday;
            RhythmParameter = LabelForDay(rule[13..]);
        }
        else
        {
            RhythmKind = MonthlyDay;
            RhythmParameter = rule.StartsWith("monthly:", StringComparison.Ordinal) ? rule[8..] : "1";
        }
    }

    private void RebuildParameters()
    {
        var old = _rhythmParameter;
        RhythmParameters.Clear();
        if (RhythmKind == MonthlyDay)
        {
            for (var day = 1; day <= 31; day++) RhythmParameters.Add(day.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            foreach (var day in DayLabels) RhythmParameters.Add(day);
        }
        RhythmParameter = RhythmParameters.Contains(old) ? old : RhythmParameters[0];
    }

    private string BuildRule()
    {
        if (RhythmKind == MonthlyDay) return $"monthly:{RhythmParameter}";
        var code = DayCodes[Array.IndexOf(DayLabels, RhythmParameter)];
        return RhythmKind == MonthlyLastWeekday ? $"monthly:last-{code}" : $"weekly:{code}";
    }

    private static string BuildTemplate(string? existing, string text)
    {
        JsonObject template;
        try
        {
            template = JsonNode.Parse(existing ?? "") as JsonObject ?? [];
        }
        catch (JsonException)
        {
            template = [];
        }
        template["text"] = text;
        template["biz_type"] ??= "周期";
        template["priority"] ??= "跟进";
        template["tags"] ??= new JsonArray("周期");
        return template.ToJsonString();
    }

    public static string TemplateText(string template)
    {
        try
        {
            using var json = JsonDocument.Parse(template);
            return json.RootElement.TryGetProperty("text", out var text) ? text.GetString() ?? "未命名规则" : "未命名规则";
        }
        catch (JsonException)
        {
            return "未命名规则";
        }
    }

    public static string DescribeRule(string rule)
    {
        if (rule.StartsWith("weekly:", StringComparison.Ordinal))
            return $"每{LabelForDay(rule[7..])}";
        if (rule.StartsWith("monthly:last-", StringComparison.Ordinal))
            return $"每月最后一个{LabelForDay(rule[13..])}";
        return rule.StartsWith("monthly:", StringComparison.Ordinal)
            ? $"每月 {rule[8..]} 日"
            : rule;
    }

    private static string LabelForDay(string code)
    {
        var index = Array.IndexOf(DayCodes, code);
        return index >= 0 ? DayLabels[index] : "周一";
    }
}
