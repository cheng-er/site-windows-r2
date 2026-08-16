namespace SiteWindows.App.Services;

internal sealed class SerializedHostSlot<T> where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private T? _current;

    public T? Current => Volatile.Read(ref _current);

    public async Task<T?> EnsureStartedAsync(Func<Task<T?>> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_current is not null) return _current;
            var started = await start().ConfigureAwait(false);
            Volatile.Write(ref _current, started);
            return started;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T?> RestartAsync(Func<T, Task> stop, Func<Task<T?>> start)
    {
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(start);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_current is { } running)
            {
                await stop(running).ConfigureAwait(false);
                Volatile.Write(ref _current, null);
            }
            var started = await start().ConfigureAwait(false);
            Volatile.Write(ref _current, started);
            return started;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(Func<T, Task> stop)
    {
        ArgumentNullException.ThrowIfNull(stop);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_current is { } running)
            {
                await stop(running).ConfigureAwait(false);
                Volatile.Write(ref _current, null);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopIfCurrentAsync(T expected, Func<T, Task> stop)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(stop);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_current, expected)) return;
            await stop(expected).ConfigureAwait(false);
            Volatile.Write(ref _current, null);
        }
        finally
        {
            _gate.Release();
        }
    }
}