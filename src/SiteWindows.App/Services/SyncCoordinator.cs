using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

public enum SyncAttemptOutcome
{
    None,
    Success,
    Partial,
    Failed,
}

public sealed record SyncStatusSnapshot(
    bool IsSyncing,
    string StateText,
    SyncAttemptOutcome LastOutcome,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? FailureSinceAt,
    int InboundCount,
    int OutboundCount,
    string FailureDetails,
    string HistoryText);

/// <summary>
/// W3-F：用可观察的 ISyncService 装饰器承接 Core SyncScheduler。
/// Core 仍执行全部同步；App 只记录每轮结构化结果供界面显示。
/// </summary>
public sealed class SyncCoordinator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly AppSettingsService _settings;
    private readonly ObservedSyncService _observed;
    private readonly ISyncScheduler _scheduler;
    private readonly Queue<string> _history = new();

    private bool _isSyncing;
    private SyncAttemptOutcome _lastOutcome;
    private DateTimeOffset? _lastSuccessAt;
    private DateTimeOffset? _lastAttemptAt;
    private DateTimeOffset? _failureSinceAt;
    private int _inboundCount;
    private int _outboundCount;
    private string _failureDetails = "";

    public SyncCoordinator(
        ISiteWindowsCoreFactory factory,
        ISyncService inner,
        AppSettingsService settings,
        Func<CancellationToken, Task> beforeSync)
    {
        _settings = settings;
        var stored = settings.LoadSyncState();
        _lastSuccessAt = stored.LastSuccessAt;
        _lastAttemptAt = stored.LastAttemptAt;
        _failureSinceAt = stored.FailureSinceAt;
        _lastOutcome = stored.LastOutcome;
        _inboundCount = stored.InboundCount;
        _outboundCount = stored.OutboundCount;
        _failureDetails = stored.LastFailure;

        _observed = new ObservedSyncService(inner, beforeSync, OnStarted, OnSucceeded, OnFailed);
        _scheduler = factory.CreateSyncScheduler(_observed, TimeSpan.FromMinutes(2));
    }

    public event Action<SyncStatusSnapshot>? StatusChanged;

    public SyncStatusSnapshot Snapshot
    {
        get
        {
            lock (_gate) return CreateSnapshot();
        }
    }

    public void Start()
    {
        _scheduler.Start();
        RaiseChanged();
    }

    public Task<SyncOnceResult> SyncNowAsync(CancellationToken cancellationToken = default) =>
        _observed.SyncOnceAsync(cancellationToken);

    public async ValueTask DisposeAsync() => await _scheduler.DisposeAsync();

    private void OnStarted()
    {
        lock (_gate)
        {
            _isSyncing = true;
            _lastAttemptAt = TimeText.SiteNow();
        }
        RaiseChanged();
    }

    private void OnSucceeded(SyncOnceResult result)
    {
        var now = TimeText.SiteNow();
        var inbound = result.Ingest.DailyLogsImported
            + result.Ingest.Inserted
            + result.Ingest.Updated
            + result.Ingest.TimelineAppended
            + result.Ingest.AutoClosed
            + result.Ingest.Acknowledged;
        var outbound = result.Export.EventsPackaged;
        var failures = DescribeFailures(result);

        lock (_gate)
        {
            _isSyncing = false;
            _lastAttemptAt = now;
            _inboundCount = inbound;
            _outboundCount = outbound;
            _failureDetails = failures;
            if (string.IsNullOrEmpty(failures))
            {
                _lastOutcome = SyncAttemptOutcome.Success;
                _lastSuccessAt = now;
                _failureSinceAt = null;
            }
            else
            {
                _lastOutcome = SyncAttemptOutcome.Partial;
                _failureSinceAt ??= now;
            }
            AppendHistory($"{now:MM-dd HH:mm} 同步完成 · 上行 {inbound} · 下行 {outbound}" +
                          (string.IsNullOrEmpty(failures) ? "" : " · 含失败明细"));
        }
        try
        {
            if (string.IsNullOrEmpty(failures))
                _settings.SaveSyncSuccess(now, inbound, outbound);
            else
                _settings.SaveSyncPartial(now, inbound, outbound, failures, _failureSinceAt!.Value);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                var persistenceFailure = $"本机同步状态保存失败：{ex.Message}";
                _failureDetails = string.IsNullOrWhiteSpace(_failureDetails)
                    ? persistenceFailure
                    : $"{_failureDetails}{Environment.NewLine}{persistenceFailure}";
                AppendHistory($"{now:MM-dd HH:mm} {persistenceFailure}");
            }
        }
        finally
        {
            RaiseChanged();
        }
    }

    private void OnFailed()
    {
        var now = TimeText.SiteNow();
        const string safeFailure = "同步轮次失败。";
        lock (_gate)
        {
            _isSyncing = false;
            _lastOutcome = SyncAttemptOutcome.Failed;
            _lastAttemptAt = now;
            _failureSinceAt ??= now;
            _failureDetails = safeFailure;
            AppendHistory($"{now:MM-dd HH:mm} {safeFailure}");
        }
        try
        {
            _settings.SaveSyncFailure(now, safeFailure, _failureSinceAt.Value);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _failureDetails = $"{safeFailure}{Environment.NewLine}本机同步状态保存失败：{ex.Message}";
                AppendHistory($"{now:MM-dd HH:mm} 本机同步状态保存失败：{ex.Message}");
            }
        }
        finally
        {
            RaiseChanged();
        }
    }

    private SyncStatusSnapshot CreateSnapshot()
    {
        var state = _isSyncing
            ? "同步进行中…"
            : _lastOutcome switch
            {
                SyncAttemptOutcome.Success => "同步正常",
                SyncAttemptOutcome.Partial => "同步完成，含失败项",
                SyncAttemptOutcome.Failed => "同步失败",
                _ => "等待首次同步",
            };
        return new SyncStatusSnapshot(
            _isSyncing,
            state,
            _lastOutcome,
            _lastSuccessAt,
            _lastAttemptAt,
            _failureSinceAt,
            _inboundCount,
            _outboundCount,
            _failureDetails,
            string.Join(Environment.NewLine, _history.Reverse()));
    }

    private void RaiseChanged() => StatusChanged?.Invoke(Snapshot);

    private void AppendHistory(string line)
    {
        _history.Enqueue(line);
        while (_history.Count > 6) _history.Dequeue();
    }

    private static string DescribeFailures(SyncOnceResult result)
    {
        var lines = result.Ingest.Failures
            .Take(6)
            .Select(f => $"{f.Stream} / {f.ItemId}：{f.Reason}")
            .Concat(result.Export.Errors.Take(6))
            .Take(8)
            .ToList();
        if (result.Ingest.FileFailed) lines.Insert(0, "上行文件处理失败。");
        return string.Join(Environment.NewLine, lines);
    }

    private sealed class ObservedSyncService : ISyncService
    {
        private readonly ISyncService _inner;
        private readonly Func<CancellationToken, Task> _beforeSync;
        private readonly Action _started;
        private readonly Action<SyncOnceResult> _succeeded;
        private readonly Action _failed;
        private readonly SemaphoreSlim _serial = new(1, 1);

        public ObservedSyncService(
            ISyncService inner,
            Func<CancellationToken, Task> beforeSync,
            Action started,
            Action<SyncOnceResult> succeeded,
            Action failed)
        {
            _inner = inner;
            _beforeSync = beforeSync;
            _started = started;
            _succeeded = succeeded;
            _failed = failed;
        }

        public Task<IngestResult> IngestAsync(CancellationToken cancellationToken = default) =>
            _inner.IngestAsync(cancellationToken);

        public Task<ExportResult> ExportAsync(CancellationToken cancellationToken = default) =>
            _inner.ExportAsync(cancellationToken);

        public async Task<SyncOnceResult> SyncOnceAsync(CancellationToken cancellationToken = default)
        {
            await _serial.WaitAsync(cancellationToken);
            try
            {
                await _beforeSync(cancellationToken);
                _started();
                try
                {
                    var result = await _inner.SyncOnceAsync(cancellationToken);
                    _succeeded(result);
                    return result;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    _failed();
                    throw;
                }
            }
            finally
            {
                _serial.Release();
            }
        }
    }
}
