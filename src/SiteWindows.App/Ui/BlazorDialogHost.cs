using System.Windows.Threading;

namespace SiteWindows.App.Ui;

/// <summary>
/// Bridges the synchronous desktop dialog contract to a Blazor modal rendered in the WebView.
/// </summary>
public sealed class BlazorDialogHost
{
    private readonly Dispatcher _dispatcher;
    private DispatcherFrame? _frame;
    private bool _result;

    public BlazorDialogHost(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public static BlazorDialogHost? Current { get; set; }

    public object? ActiveDialog { get; private set; }

    public event Action? Changed;

    public bool ShowModal(object dialogViewModel)
    {
        if (!_dispatcher.CheckAccess())
            return _dispatcher.Invoke(() => ShowModal(dialogViewModel));

        // 不支持嵌套打开。R1 改为一律 BeginInvoke 后，用户双击会排两次投递，第二次会在
        // 第一次的嵌套泵里跑到这儿——那是正常的用户操作，不是编程错误，忽略即可，绝不能抛
        // （在 Dispatcher 回调里抛未捕获异常会直接崩掉整个程序）。
        if (_frame is not null) return false;

        _result = false;
        var frame = new DispatcherFrame();
        _frame = frame;
        ActiveDialog = dialogViewModel;
        Changed?.Invoke();

        try
        {
            Dispatcher.PushFrame(frame);
            return _result;
        }
        finally
        {
            _frame = null;
            ActiveDialog = null;
        }
    }

    public void Complete(bool result)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(() => Complete(result));
            return;
        }

        if (_frame is null) return;
        _result = result;
        ActiveDialog = null;
        Changed?.Invoke();
        _frame.Continue = false;
    }

    public void Cancel() => Complete(false);
}
