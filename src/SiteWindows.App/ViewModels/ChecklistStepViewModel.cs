using System.Windows.Input;
using SiteWindows.App.Services;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// CR-009 分条清单的可勾选显示行。实际写入仍由宿主调用 IItemWriter.SetStepDoneAsync，
/// 本对象只承载展示态和防连点状态。
/// </summary>
public sealed class ChecklistStepViewModel : ViewModelBase
{
    private readonly Func<ChecklistStepViewModel, Task> _toggle;
    private bool _isBusy;

    public ChecklistStepViewModel(
        int index,
        NextStepEntry entry,
        Func<ChecklistStepViewModel, Task> toggle)
    {
        Index = index;
        Text = entry.Text;
        IsDone = entry.Done;
        DoneAt = entry.DoneAt;
        _toggle = toggle;
        ToggleCommand = new RelayCommand(async _ => await ToggleAsync());
    }

    /// <summary>传给 Core 的稳定数组下标。</summary>
    public int Index { get; }
    public string Text { get; }
    public bool IsDone { get; }
    public string DoneAt { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) Raise(nameof(CanToggle));
        }
    }

    public bool CanToggle => !IsBusy;
    public ICommand ToggleCommand { get; }

    /// <summary>
    /// ToggleButton 采用 OneWay 绑定：点击后由写成功的刷新结果重建行；失败时强制把视觉态拨回。
    /// </summary>
    public void RestoreVisual() => Raise(nameof(IsDone));

    private async Task ToggleAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _toggle(this);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
