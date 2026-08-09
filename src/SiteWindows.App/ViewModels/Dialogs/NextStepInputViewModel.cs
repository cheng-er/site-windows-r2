using System.Windows.Input;
using SiteWindows.App.Services;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// NextStepsEditor 的一行（CR-009 输入侧）。
/// 承载 Done/DoneAt 以便编辑已有清单时保留勾选态；新建行恒为 false/""，界面暂不提供勾选。
/// 上移/下移/删除为集合操作，由父 VM 注入回调，行命令只做转发。
/// </summary>
public sealed class NextStepInputViewModel : ViewModelBase
{
    public NextStepInputViewModel(
        string text,
        bool done,
        string doneAt,
        Action<NextStepInputViewModel> moveUp,
        Action<NextStepInputViewModel> moveDown,
        Action<NextStepInputViewModel> remove)
    {
        _text = text;
        Done = done;
        DoneAt = doneAt;
        MoveUpCommand = new RelayCommand(_ => moveUp(this));
        MoveDownCommand = new RelayCommand(_ => moveDown(this));
        RemoveCommand = new RelayCommand(_ => remove(this));
    }

    private string _text;
    /// <summary>分条文本（提交时去空白；空白行剔除）。</summary>
    public string Text
    {
        get => _text;
        set => Set(ref _text, value);
    }

    /// <summary>勾选态（编辑已有清单时保留；输入侧只读不改）。</summary>
    public bool Done { get; }

    /// <summary>勾选时间 ISO 或空串（随 Done 保留）。</summary>
    public string DoneAt { get; }

    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand RemoveCommand { get; }

    /// <summary>转存储分条（Text 未 Trim，由 NextStepList 序列化统一处理）。</summary>
    public NextStepEntry ToEntry() => new(Text, Done, DoneAt);
}
