using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「完成闭环」弹窗 VM（WPF 无关）。
/// 02§四：闭环必须 result 非空（Core 终裁）；提交前二次确认——闭环后不可重开。
/// </summary>
public sealed class CloseItemDialogViewModel : ViewModelBase
{
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool> _dismiss;

    public CloseItemDialogViewModel(IWriteHost host, ItemCardViewModel card, Action<bool> dismiss)
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        Subtitle = DialogText.FirstLine(card.Text);
        RequestCloseCommand = new RelayCommand(_ => IsConfirming = true);
        ConfirmCommand = new RelayCommand(async _ => await SubmitAsync());
        BackCommand = new RelayCommand(_ => IsConfirming = false);
    }

    /// <summary>副标题：事项首行（超 40 字截断）。</summary>
    public string Subtitle { get; }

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

    /// <summary>确认闭环：status=已闭环 + result；失败退回编辑态并原样显示错误。</summary>
    public async Task<bool> SubmitAsync()
    {
        if (IsBusy) return false;
        ErrorText = "";
        IsBusy = true;
        try
        {
            var patch = new ItemPatch(new Dictionary<string, object?>
            {
                ["status"] = "已闭环",
                ["result"] = ResultText.Trim(),
            });
            await _host.Writer.PatchAsync(_card.Id, patch);
            _host.ShowToast("已闭环");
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
