using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

public sealed record PeerSyncSnapshot(
    bool IsRunning,
    string StateText,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessAt,
    int AppliedCount,
    int ConflictCount,
    IReadOnlyList<PeerC2CPeerResult> Peers,
    string Error);

/// <summary>
/// App-owned C2C polling loop. The registry-backed delegates are evaluated for every run so the
/// enable switch and primary/secondary role take effect without rebuilding Core services.
/// </summary>
public sealed class PeerSyncCoordinator : IAsyncDisposable
{
    private readonly IPeerC2CService _service;
    private readonly IPeerDeviceService _devices;
    private readonly Func<bool> _isEnabled;
    private readonly Func<string> _role;
    private readonly TimeSpan _interval;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _activeSync = new();
    private CancellationTokenSource? _activeRun;
    private Task? _loop;
    private PeerSyncSnapshot _snapshot = new(
        false, "多端同步未启动", null, null, 0, 0, Array.Empty<PeerC2CPeerResult>(), "");

    public PeerSyncCoordinator(
        IPeerC2CService service,
        IPeerDeviceService devices,
        Func<bool> isEnabled,
        Func<string> role,
        TimeSpan? interval = null,
        Func<DateTimeOffset>? clock = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        _role = role ?? throw new ArgumentNullException(nameof(role));
        _interval = interval ?? TimeSpan.FromMinutes(2);
        _clock = clock ?? TimeText.SiteNow;
        if (_interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
    }

    public event Action<PeerSyncSnapshot>? StatusChanged;

    public PeerSyncSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public static bool ShouldRunPhoneSync(bool multiEndpointEnabled, string? role) =>
        !multiEndpointEnabled
        || !string.Equals(role?.Trim(), "secondary", StringComparison.OrdinalIgnoreCase);

    public void Start()
    {
        if (_loop is not null) return;
        if (!_isEnabled()) PublishDisabled();
        _loop = RunLoopAsync(_lifetime.Token);
    }

    public void NotifyConfigurationChanged()
    {
        lock (_activeSync)
        {
            _activeRun?.Cancel();
        }

        if (!_isEnabled()) PublishDisabled();
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public Task<PeerC2CRunResult> SyncNowAsync(CancellationToken ct = default) =>
        RunOnceAsync(ct);

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var wakeTask = _wake.WaitAsync(ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_isEnabled()) await RunOnceAsync(ct);

                var delayTask = Task.Delay(_interval, ct);
                var completed = await Task.WhenAny(delayTask, wakeTask);
                if (completed == wakeTask)
                {
                    await wakeTask;
                    wakeTask = _wake.WaitAsync(ct);
                }
                else
                {
                    await delayTask;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }

    private async Task<PeerC2CRunResult> RunOnceAsync(CancellationToken callerToken)
    {
        if (!_isEnabled())
        {
            PublishDisabled();
            return new PeerC2CRunResult { Error = "多端同步已关闭。" };
        }

        var role = _role().Trim().ToLowerInvariant();
        if (role is not ("primary" or "secondary"))
        {
            Publish(Snapshot with
            {
                IsRunning = false,
                StateText = "多端同步配置未完成",
                Error = "请选择主机或从机角色。",
            });
            return new PeerC2CRunResult { Error = "请选择主机或从机角色。" };
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _lifetime.Token);
        await _runGate.WaitAsync(linked.Token);
        try
        {
            if (!_isEnabled())
            {
                PublishDisabled();
                return new PeerC2CRunResult { Error = "多端同步已关闭。" };
            }

            lock (_activeSync) _activeRun = linked;
            var attemptAt = _clock();
            Publish(Snapshot with
            {
                IsRunning = true,
                StateText = "多端同步中…",
                LastAttemptAt = attemptAt,
                Error = "",
            });

            try
            {
                var deviceId = await _devices.GetOrCreateDeviceIdAsync(linked.Token);
                var result = await _service.SyncOnceAsync(
                    deviceId,
                    relayPhoneChanges: role == "primary",
                    attemptAt,
                    linked.Token);
                var error = result.Succeeded
                    ? ""
                    : string.IsNullOrWhiteSpace(result.Error)
                        ? string.Join("；", result.Peers.Where(peer => !peer.Succeeded).Select(peer => $"{peer.DeviceId}：{peer.Error}"))
                        : result.Error;
                Publish(new PeerSyncSnapshot(
                    false,
                    result.Succeeded ? "多端同步正常" : "多端同步失败",
                    attemptAt,
                    result.Succeeded ? attemptAt : Snapshot.LastSuccessAt,
                    result.AppliedCount,
                    result.ConflictCount,
                    result.Peers,
                    error));
                return result;
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                if (!_isEnabled()) PublishDisabled();
                else if (!_lifetime.IsCancellationRequested)
                {
                    Publish(Snapshot with
                    {
                        IsRunning = false,
                        StateText = "多端同步已取消",
                        Error = "本轮已因配置变化取消。",
                    });
                }

                return new PeerC2CRunResult { Error = "本轮多端同步已取消。" };
            }
            catch (Exception exception)
            {
                Publish(Snapshot with
                {
                    IsRunning = false,
                    StateText = "多端同步失败",
                    Error = exception.Message,
                });
                return new PeerC2CRunResult { Error = exception.Message };
            }
            finally
            {
                lock (_activeSync)
                {
                    if (ReferenceEquals(_activeRun, linked)) _activeRun = null;
                }
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    private void PublishDisabled() => Publish(Snapshot with
    {
        IsRunning = false,
        StateText = "多端同步已关闭",
        Error = "",
    });

    private void Publish(PeerSyncSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        StatusChanged?.Invoke(snapshot);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        lock (_activeSync) _activeRun?.Cancel();
        if (_wake.CurrentCount == 0) _wake.Release();
        if (_loop is not null) await _loop;
        _lifetime.Dispose();
        _wake.Dispose();
        _runGate.Dispose();
    }
}
