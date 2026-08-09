using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「确认入账（待补全）」补全面板 VM（WPF 无关）。
/// 被「确认入账」弹窗与卷宗抽屉共用：抽屉用时不传 dismiss。
/// 缺失口径（02§五，2026-08-08 澄清）：issue 缺 分类|部位|下一步动作，task 缺 截止|下一步动作。
/// 保存只上送与库内原值不同且非空的字段；下一步留空先给软提醒，可「仍要入账」。
/// </summary>
public sealed class CompletionPanelViewModel : ViewModelBase
{
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool>? _dismiss;

    public CompletionPanelViewModel(IWriteHost host, ItemCardViewModel card, Action<bool>? dismiss = null)
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        var model = card.Model;

        IsIssue = card.IsIssue;
        IsTask = card.IsTask;
        Subtitle = DialogText.FirstLine(model.Text);

        // 预填（05 界面规格）：分类空则默认「安全」；时间转录入格式 yyyy-MM-dd HH:mm
        _selectedCategory = string.IsNullOrWhiteSpace(model.Category) ? "安全" : model.Category;
        _siteArea = model.SiteArea;
        _nextAction = model.NextAction;
        _dueAtText = FormatInput(model.DueAt);
        _remindAtText = FormatInput(model.RemindAt);
        _linkedNode = model.LinkedNode;

        MissingText = ComputeMissing(model);

        SaveCommand = new RelayCommand(async _ =>
        {
            // 下一步留空 → 软提醒（02§五：写清由谁、在何时、完成什么），不硬拦
            if (string.IsNullOrWhiteSpace(NextAction)) IsSoftWarning = true;
            else await SubmitAsync();
        });
        SoftConfirmCommand = new RelayCommand(async _ => await SubmitAsync());
        SoftBackCommand = new RelayCommand(_ => IsSoftWarning = false);
    }

    public IReadOnlyList<string> Categories { get; } = ["安全", "质量", "进度", "协调"];

    public bool IsIssue { get; }
    public bool IsTask { get; }

    /// <summary>弹窗副标题用：事项首行（抽屉忽略此属性）。</summary>
    public string Subtitle { get; }

    /// <summary>缺失字段中文名（按模型原值一次性计算，如「缺：截止、下一步动作」；无缺失为空串）。</summary>
    public string MissingText { get; }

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

    private string _nextAction;
    public string NextAction
    {
        get => _nextAction;
        set => Set(ref _nextAction, value);
    }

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

    /// <summary>入账提交：只上送有变化且非空的字段；空变更 / 写失败红条原样显示。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";
        var model = _card.Model;

        DateTimeOffset? due;
        DateTimeOffset? remind;
        try
        {
            due = IsTask ? TimeText.ParseInput(DueAtText) : null;
            remind = TimeText.ParseInput(RemindAtText);
        }
        catch (FormatException ex)
        {
            ErrorText = ex.Message;
            IsSoftWarning = false;
            return false;
        }

        // 收集与库内原值不同且非空的字段（04§四 PATCH 白名单键名）
        var fields = new Dictionary<string, object?>();
        if (IsIssue && SelectedCategory != model.Category)
            fields["category"] = SelectedCategory;
        if (!string.IsNullOrWhiteSpace(SiteArea) && SiteArea.Trim() != model.SiteArea)
            fields["site_area"] = SiteArea.Trim();
        if (!string.IsNullOrWhiteSpace(NextAction) && NextAction.Trim() != model.NextAction)
            fields["next_action"] = NextAction.Trim();
        if (IsTask && due is { } d && DueAtText.Trim() != FormatInput(model.DueAt))
            fields["due_at"] = TimeText.ToIso(d);
        if (remind is { } r && RemindAtText.Trim() != FormatInput(model.RemindAt))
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

    private string ComputeMissing(SiteItem model)
    {
        var names = new List<string>();
        if (IsIssue)
        {
            if (string.IsNullOrWhiteSpace(model.Category)) names.Add("分类");
            if (string.IsNullOrWhiteSpace(model.SiteArea)) names.Add("部位");
            if (string.IsNullOrWhiteSpace(model.NextAction)) names.Add("下一步动作");
        }
        else if (IsTask)
        {
            if (string.IsNullOrWhiteSpace(model.DueAt)) names.Add("截止");
            if (string.IsNullOrWhiteSpace(model.NextAction)) names.Add("下一步动作");
        }
        return names.Count == 0 ? "" : $"缺：{string.Join("、", names)}";
    }
}
