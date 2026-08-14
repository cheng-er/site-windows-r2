using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「闭环」弹窗 VM（WPF 无关）。
/// 正常闭环和 CR-009 终止闭环共用同一 result 必填、二次确认流程；最终写入只走 CloseAsync。
/// </summary>
public sealed class CloseItemDialogViewModel : ViewModelBase
{
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool> _dismiss;
    private readonly CloseMode _mode;

    public CloseItemDialogViewModel(
        IWriteHost host,
        ItemCardViewModel card,
        Action<bool> dismiss,
        CloseMode mode = CloseMode.Normal)
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        _mode = mode;
        Subtitle = DialogText.FirstLine(card.Text);
        RequestCloseCommand = new RelayCommand(_ => IsConfirming = true);
        ConfirmCommand = new RelayCommand(async _ => await SubmitAsync());
        BackCommand = new RelayCommand(_ => IsConfirming = false);
    }

    /// <summary>副标题：事项首行（超 40 字截断）。</summary>
    public string Subtitle { get; }
    public string DialogTitle => _mode == CloseMode.Terminate ? "终止闭环" : "完成闭环";
    public string ResultHint => _mode == CloseMode.Terminate
        ? "请说明终止原因，例如「不办了」"
        : "「已协调解决」「不办了」都合法";
    public string ConfirmationText => _mode == CloseMode.Terminate
        ? "终止后不可重开，确认终止闭环？"
        : "闭环后不可重开，确认闭环？";
    public string ConfirmButtonText => _mode == CloseMode.Terminate ? "确认终止" : "确认闭环";

    private string _resultText = "";
    /// <summary>闭环结果（「已协调解决」「不办了」均合法）。</summary>
    public string ResultText
    {
        get => _resultText;
        set
        {
            if (Set(ref _resultText, value)) Raise(nameof(CanSubmit));
        }
    }

    private bool _isConfirming;
    /// <summary>二次确认态：显示不可逆红条与确认/返回按钮。</summary>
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
            if (Set(ref _isBusy, value)) Raise(nameof(CanSubmit));
        }
    }

    public bool CanSubmit => !IsBusy && !string.IsNullOrWhiteSpace(ResultText);

    public ICommand RequestCloseCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand BackCommand { get; }

    /// <summary>确认闭环：由 Core 统一校验分条硬拦、审计、时间线与终止语义。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";
        if (!_card.CanClose)
        {
            ErrorText = "仅日常提醒、现场问题和工作任务可以闭环";
            return false;
        }
        IsBusy = true;
        try
        {
            await _host.Writer.CloseAsync(_card.Id, ResultText.Trim(), _mode);
            _host.ShowToast(_mode == CloseMode.Terminate ? "已终止闭环" : "已闭环");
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
