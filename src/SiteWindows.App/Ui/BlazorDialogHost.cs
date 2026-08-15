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

        if (_frame is not null)
            throw new InvalidOperationException("Blazor 对话框不支持嵌套打开。");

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
