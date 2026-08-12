using System.Windows.Input;

namespace SiteWindows.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?>? _execute;
    private readonly Func<object?, Task>? _executeAsync;
    private readonly Action<Exception>? _onError;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    /// <summary>
    /// R5：异步命令走 Func&lt;Task&gt; 路径 —— Execute 不再产生 async void；
    /// 任务在 try/catch 内等待，异常经 onError（既有宿主错误通道，如 IWriteHost.ShowToast / VM ErrorText）上报，
    /// 绝不逃逸到 Dispatcher 撕裂进程。未给 onError 时静默（调用体通常已自行上报，如弹窗 SubmitAsync 的 ErrorText）。
    /// </summary>
    public RelayCommand(Func<object?, Task> execute, Action<Exception>? onError = null, Predicate<object?>? canExecute = null)
    {
        _executeAsync = execute;
        _onError = onError;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter)
    {
        if (_executeAsync is null)
        {
            _execute!(parameter);
            return;
        }

        _ = ExecuteAsync(parameter);
    }

    private async Task ExecuteAsync(object? parameter)
    {
        try
        {
            await _executeAsync!(parameter);
        }
        catch (Exception exception)
        {
            _onError?.Invoke(exception);
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
