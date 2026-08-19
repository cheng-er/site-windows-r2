using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「转为待办」弹窗 VM（WPF 无关）。CR-B10 改名：原叫「升格为任务」——
/// 「任务」是 CR-099 已退役的词，「升格」也不说来源与去向。Core 侧的历史文案不动（见实施报告）。
/// 原文与发现照片由 Core 从源「记录」承接；此处只补待办字段。
/// 确认态提示：源记录将归档并关联新待办，操作不可逆。
/// </summary>
public sealed class PromoteDialogViewModel : ViewModelBase
{
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool> _dismiss;

    public PromoteDialogViewModel(IWriteHost host, ItemCardViewModel card, Action<bool> dismiss)
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        NextStepCommand = new RelayCommand(_ => IsConfirming = true);
        ConfirmCommand = new RelayCommand(async _ => await SubmitAsync());
        BackCommand = new RelayCommand(_ => IsConfirming = false);
    }

    public IReadOnlyList<string> Priorities { get; } = ["督办", "跟进", "记录"];

    /// <summary>预览原文（随手记全文）。</summary>
    public string SourceText => _card.Text;
    public int PhotoCount => _card.Photos.Count;
    public bool HasPhotos => PhotoCount > 0;

    private string _dueAtText = "";
    public string DueAtText
    {
        get => _dueAtText;
        set => Set(ref _dueAtText, value);
    }

    private string _remindAtText = "";
    public string RemindAtText
    {
        get => _remindAtText;
        set => Set(ref _remindAtText, value);
    }

    private string _selectedPriority = "跟进";
    public string SelectedPriority
    {
        get => _selectedPriority;
        set => Set(ref _selectedPriority, value);
    }

    private string _nextAction = "";
    public string NextAction
    {
        get => _nextAction;
        set => Set(ref _nextAction, value);
    }

    private bool _isConfirming;
    public bool IsConfirming
    {
        get => _isConfirming;
        private set => Set(ref _isConfirming, value);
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

    /// <summary>按钮可用态（RelayCommand 的 CanExecuteChanged 是空实现，IsEnabled 直接绑这个）。</summary>
    public bool IsIdle => !IsBusy;

    public ICommand NextStepCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand BackCommand { get; }

    /// <summary>确认转换：PromotionDraft 只带可补字段；失败红条原样显示并退回编辑态。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";
        if (!_card.CanPromote)
        {
            ErrorText = "仅记录可转为待办";
            return false;
        }

        DateTimeOffset? due;
        DateTimeOffset? remind;
        try
        {
            due = TimeText.ParseInput(DueAtText);
            remind = TimeText.ParseInput(RemindAtText);
        }
        catch (FormatException ex)
        {
            ErrorText = ex.Message;
            IsConfirming = false;
            return false;
        }

        IsBusy = true;
        try
        {
            var draft = new PromotionDraft
            {
                DueAt = due is { } d ? TimeText.ToIso(d) : "",
                RemindAt = remind is { } r ? TimeText.ToIso(r) : "",
                Priority = SelectedPriority,
                NextAction = NextAction.Trim(),
            };
            await _host.Writer.PromoteAsync(_card.Id, draft);
            _host.ShowToast("已转为待办");
            await _host.RefreshAllAsync();
            _dismiss(true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            IsConfirming = false;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
