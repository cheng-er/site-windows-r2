using System.IO;
using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Contracts;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// R7：AI 会话宿主 —— 三个 gate（_aiGate/_aiSurfaceGate/_aiLifetime）+ 客户端创建/退休/释放。
/// 从 MainViewModel 纯移动而来，行为与顺序零改动；主壳经 Func 回调读取停止标志与页面实例。
/// </summary>
internal sealed class AiSessionHost
{
    private readonly Func<bool> _isStopping;
    private readonly Func<WorkbenchViewModel?> _workbench;
    private readonly Func<IssuesViewModel?> _issues;
    private readonly SemaphoreSlim _aiGate = new(1, 1);
    private readonly SemaphoreSlim _aiSurfaceGate = new(1, 1);
    private readonly CancellationTokenSource _aiLifetime = new();
    private IAiClient? _aiClient;
    private readonly List<IAiClient> _retiredAiClients = [];
    private int _activeAiOperations;
    private TaskCompletionSource _aiIdle = CompletedSignal();
    private volatile bool _isAiConfigured;

    public AiSessionHost(
        Func<bool> isStopping,
        Func<WorkbenchViewModel?> workbench,
        Func<IssuesViewModel?> issues)
    {
        _isStopping = isStopping;
        _workbench = workbench;
        _issues = issues;
    }

    public bool IsAiConfigured => _isAiConfigured;

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    public async Task<T> WithClientAsync<T>(
        Func<IAiClient, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (_isStopping()) throw new OperationCanceledException("应用正在退出。", cancellationToken);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _aiLifetime.Token);
        var effectiveToken = linkedCancellation.Token;
        IAiClient client;
        await _aiGate.WaitAsync(effectiveToken);
        try
        {
            if (_isStopping()) throw new OperationCanceledException("应用正在退出。", effectiveToken);
            if (_aiClient is null) ReloadAiClientCore();
            client = _aiClient!;
            if (_activeAiOperations++ == 0)
                _aiIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        finally
        {
            _aiGate.Release();
        }
        try
        {
            return await action(client, effectiveToken);
        }
        finally
        {
            await _aiGate.WaitAsync(CancellationToken.None);
            try
            {
                if (--_activeAiOperations == 0) _aiIdle.TrySetResult();
            }
            finally
            {
                _aiGate.Release();
            }
        }
    }

    private void ReloadAiClientCore()
    {
        var replacement = new SiteWindowsCoreFactory().CreateAiClientFromConfig(AppEnvironment.SyncConfigPath);
        var previous = _aiClient;
        _aiClient = replacement;
        _isAiConfigured = replacement.IsConfigured;
        if (previous is not null) _retiredAiClients.Add(previous);
    }

    public async Task ReloadAiClientAsync(CancellationToken cancellationToken = default)
    {
        var refreshSurfaces = false;
        await _aiGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping()) throw new OperationCanceledException("应用正在退出。", cancellationToken);
            ReloadAiClientCore();
            refreshSurfaces = true;
        }
        finally
        {
            _aiGate.Release();
        }
        if (refreshSurfaces)
            _ = RefreshAiSurfacesAsync(
                CancellationToken.None,
                waitForTurn: true);
    }

    /// <summary>配置损坏时的降级客户端（保证不存在的配置路径 → Core 未配置客户端）。</summary>
    public async Task EnsureDisabledClientAfterFailureAsync(
        ISiteWindowsCoreFactory factory,
        CancellationToken cancellationToken)
    {
        await _aiGate.WaitAsync(cancellationToken);
        try
        {
            if (!_isStopping() && _aiClient is null)
            {
                var disabledConfig = Path.Combine(
                    Path.GetTempPath(),
                    "SiteWindows.App",
                    $".ai-disabled-{Guid.NewGuid():N}.json");
                _aiClient = factory.CreateAiClientFromConfig(disabledConfig);
                _isAiConfigured = false;
            }
        }
        finally
        {
            _aiGate.Release();
        }
    }

    public async Task RefreshAiSurfacesAsync(
        CancellationToken cancellationToken,
        bool waitForTurn = false)
    {
        if (_isStopping()) return;
        if (waitForTurn)
            await _aiSurfaceGate.WaitAsync(cancellationToken);
        else if (!_aiSurfaceGate.Wait(0))
            return;
        try
        {
            if (_isStopping()) return;
            var tasks = new List<Task>();
            if (_workbench() is { } workbench) tasks.Add(workbench.LoadPrefillSuggestionsAsync(cancellationToken));
            if (_issues() is { } issues) tasks.Add(issues.RefreshAiReviewAsync(cancellationToken));
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping())
        {
            // 退出时取消后台建议，不影响本地页面和写路径。
        }
        catch
        {
            // 各页面自行保留规则建议/降级文案；后台 AI 失败不能反向阻断主界面。
        }
        finally
        {
            _aiSurfaceGate.Release();
        }
    }

    /// <summary>关停步骤「AI 请求收尾」原样主体。</summary>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        await _aiGate.WaitAsync(cancellationToken);
        Task aiIdle;
        try
        {
            aiIdle = _aiIdle.Task;
        }
        finally
        {
            _aiGate.Release();
        }

        await aiIdle.WaitAsync(cancellationToken);
    }

    /// <summary>关停步骤「AI 客户端释放」原样主体。</summary>
    public async Task DisposeClientsAsync(CancellationToken cancellationToken)
    {
        await _aiGate.WaitAsync(cancellationToken);
        try
        {
            _aiClient?.Dispose();
            foreach (var retired in _retiredAiClients) retired.Dispose();
            _retiredAiClients.Clear();
            _aiClient = null;
            _isAiConfigured = false;
        }
        finally
        {
            _aiGate.Release();
        }
    }

    public void CancelLifetime() => _aiLifetime.Cancel();
}
