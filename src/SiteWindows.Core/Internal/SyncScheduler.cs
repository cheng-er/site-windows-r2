using SiteWindows.Core.Contracts;

namespace SiteWindows.Core.Internal;

internal sealed class SyncScheduler : ISyncScheduler
{
    private readonly object _gate = new();
    private readonly ISyncService _syncService;
    private readonly TimeSpan _interval;
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private string? _lastFailure;
    private DateTimeOffset? _lastFailureAt;

    public SyncScheduler(ISyncService syncService, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(syncService);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval));
        }

        _syncService = syncService;
        _interval = interval;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _loop is { IsCompleted: false };
            }
        }
    }

    public string? LastFailure
    {
        get
        {
            lock (_gate)
            {
                return _lastFailure;
            }
        }
    }

    public DateTimeOffset? LastFailureAt
    {
        get
        {
            lock (_gate)
            {
                return _lastFailureAt;
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            _lastFailure = null;
            _lastFailureAt = null;
            _loop = RunAsync(_cancellation.Token);
        }
    }

    public async Task StopAsync()
    {
        Task? loop;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            loop = _loop;
            cancellation = _cancellation;
            _loop = null;
            _cancellation = null;
        }

        if (loop is null || cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            await loop;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Expected when the application asks the loop to stop.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_interval);
        var consecutiveFailures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _syncService.SyncOnceAsync(cancellationToken);
                ClearFailure();
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // 不回显原始传输异常（可能含 WebDAV 凭据），只记类别。
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 8);
                RecordFailure(exception.GetType().Name);
            }

            // Nit 6：失败退避 —— 每轮失败后等待 2^n × interval（上限 8×），成功即复位为正常节拍。
            try
            {
                if (consecutiveFailures > 0)
                {
                    var backoff = TimeSpan.FromTicks(
                        _interval.Ticks * Math.Min(1L << Math.Min(consecutiveFailures, 3), 8));
                    await Task.Delay(backoff, cancellationToken);
                }
                else if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void ClearFailure()
    {
        lock (_gate)
        {
            _lastFailure = null;
            _lastFailureAt = null;
        }
    }

    private void RecordFailure(string category)
    {
        lock (_gate)
        {
            _lastFailure = $"同步轮次失败（{category}）。";
            _lastFailureAt = DateTimeOffset.UtcNow;
        }
    }
}
