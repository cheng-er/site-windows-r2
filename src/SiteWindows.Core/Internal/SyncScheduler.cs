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
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _syncService.SyncOnceAsync(cancellationToken);
                ClearFailure();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Do not surface raw transport exceptions: they can contain WebDAV credentials.
                RecordFailure();
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken))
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

    private void RecordFailure()
    {
        lock (_gate)
        {
            _lastFailure = "同步轮次失败。";
            _lastFailureAt = DateTimeOffset.UtcNow;
        }
    }
}
