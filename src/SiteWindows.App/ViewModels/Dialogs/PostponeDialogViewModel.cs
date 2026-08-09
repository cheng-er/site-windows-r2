using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// F3「推迟提醒」弹窗 VM（WPF 无关）。
/// 三档：1 小时后 / 今晚 20:00 / 明早 08:00，一律按现场墙钟（+08:00）计算。
/// </summary>
public sealed class PostponeDialogViewModel : ViewModelBase
{
    private readonly IWriteHost _host;
    private readonly ItemCardViewModel _card;
    private readonly Action<bool> _dismiss;

    public PostponeDialogViewModel(IWriteHost host, ItemCardViewModel card, Action<bool> dismiss)
    {
        _host = host;
        _card = card;
        _dismiss = dismiss;
        Subtitle = DialogText.FirstLine(card.Text);
        PostponeCommand = new RelayCommand(async p =>
        {
            if (p is string kind) await SubmitAsync(kind);
        });
    }

    /// <summary>副标题：事项首行（超 40 字截断）。</summary>
    public string Subtitle { get; }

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

    /// <summary>三档按钮可用态（防重击）。</summary>
    public bool IsIdle => !IsBusy;

    public ICommand PostponeCommand { get; }

    /// <summary>harness 入口：kind ∈ "hour" / "tonight" / "tomorrow"。</summary>
    public async Task<bool> SubmitAsync(string kind)
    {
        if (IsBusy) return false;
        ErrorText = "";

        // 现场墙钟（02 数据字典：写库时间一律 +08:00 现场时间）
        var now = TimeText.SiteNow();
        ReminderDelay delay;
        try
        {
            delay = ReminderSchedule.Resolve(kind, now);
        }
        catch (ArgumentOutOfRangeException)
        {
            ErrorText = $"未知推迟档位：{kind}";
            return false;
        }

        IsBusy = true;
        try
        {
            var patch = new ItemPatch(new Dictionary<string, object?>
            {
                ["remind_at"] = TimeText.ToIso(delay.At),
            });
            await _host.Writer.PatchAsync(_card.Id, patch);
            _host.ShowToast($"已推迟到 {delay.Label}");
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
}
