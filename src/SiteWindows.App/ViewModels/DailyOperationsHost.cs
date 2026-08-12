using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// R7：每日操作宿主 —— 每日备份 / 周期结算 / 提醒扫描与派发。
/// 从 MainViewModel 纯移动而来；设置页状态、Toast、数据库错误、托盘注意态、整站刷新全部经回调回主壳，
/// gate 获取/释放配对与原顺序逐字不变。
/// </summary>
internal sealed class DailyOperationsHost
{
    private readonly Func<bool> _isStopping;
    private readonly Func<IQueryService?> _query;
    private readonly Func<bool> _hasTrayAttention;
    private readonly Action<bool> _applyTrayAttention;
    private readonly Action<string> _showToast;
    private readonly Action<string> _setDatabaseError;
    private readonly Func<Task> _refreshCoreAsync;
    private readonly Func<SettingsViewModel?> _settings;
    private readonly Action<string, string> _log;

    private readonly SemaphoreSlim _reminderGate = new(1, 1);
    private readonly SemaphoreSlim _backupGate = new(1, 1);
    private readonly SemaphoreSlim _settlementGate = new(1, 1);
    private readonly HashSet<string> _lastReportedReminderSkips = new(StringComparer.Ordinal);

    private IReminderService? _reminder;
    private IMaintenanceService? _maintenance;
    private IRecurrenceService? _recurrenceService;
    private DateOnly? _lastBackupDay;
    private DateOnly? _lastSettlementDay;

    public DailyOperationsHost(
        Func<bool> isStopping,
        Func<IQueryService?> query,
        Func<bool> hasTrayAttention,
        Action<bool> applyTrayAttention,
        Action<string> showToast,
        Action<string> setDatabaseError,
        Func<Task> refreshCoreAsync,
        Func<SettingsViewModel?> settings,
        Action<string, string> log)
    {
        _isStopping = isStopping;
        _query = query;
        _hasTrayAttention = hasTrayAttention;
        _applyTrayAttention = applyTrayAttention;
        _showToast = showToast;
        _setDatabaseError = setDatabaseError;
        _refreshCoreAsync = refreshCoreAsync;
        _settings = settings;
        _log = log;
    }

    public void Attach(IReminderService reminder, IMaintenanceService maintenance, IRecurrenceService recurrenceService)
    {
        _reminder = reminder;
        _maintenance = maintenance;
        _recurrenceService = recurrenceService;
    }

    /// <summary>验收钩子：模拟跨日后，下一次窗口操作将先备份并结算周期规则。</summary>
    public void SimulateCrossDay(DateOnly yesterday)
    {
        _lastBackupDay = yesterday;
        _lastSettlementDay = yesterday;
    }

    public async Task ScanRemindersAsync()
    {
        if (_isStopping() || _reminder is null || !await _reminderGate.WaitAsync(0)) return;
        try
        {
            if (_isStopping()) return;

            // CR-023：备份自己失败就自己报，不再冒充「提醒扫描失败」，也不再拖垮整轮扫描。
            try
            {
                await EnsureDailyBackupAsync();
            }
            catch (Exception exception)
            {
                _log("backup", $"每日备份失败：{exception.Message}");
                _setDatabaseError($"每日备份失败：{exception.Message}");
            }

            if (_isStopping()) return;

            ReminderScanResult scanResult;
            try
            {
                scanResult = await _reminder.ScanAsync(TimeText.SiteNow());
            }
            catch (Exception exception)
            {
                _log("reminder", $"扫描查询失败：{exception.Message}");
                _setDatabaseError($"提醒扫描失败：{exception.Message}");
                return;
            }

            // §8.2：坏时间戳只跳过该条；把逐条安全报告写诊断日志并交给设置页摘要。
            // L-11：脏行诊断按 (item, kind) 去重 —— 同一组脏行不每个 tick 重记；
            // 干净扫描复位诊断，脏行修好后旧文案不再残留。
            var skipKeys = scanResult.Skipped
                .Select(skip => $"{skip.ItemId}\u001f{skip.Kind}")
                .ToHashSet(StringComparer.Ordinal);
            if (skipKeys.Count == 0)
            {
                if (_lastReportedReminderSkips.Count > 0)
                {
                    _lastReportedReminderSkips.Clear();
                    _settings()?.ClearReminderDiagnostics();
                }
            }
            else if (!skipKeys.SetEquals(_lastReportedReminderSkips))
            {
                var summary = $"提醒扫描跳过 {scanResult.Skipped.Count} 条无法解析的提醒时间："
                    + string.Join("；", scanResult.Skipped.Select(skip => $"{skip.ItemId} {skip.Kind}"));
                _log("reminder", summary);
                _settings()?.ApplyReminderDiagnostics(summary);
                _lastReportedReminderSkips.Clear();
                _lastReportedReminderSkips.UnionWith(skipKeys);
            }

            // CR-023：逐条派发，一条失败不影响其余（D5）。
            var dispatcher = new ReminderDispatcher(
                WindowsNotificationService.Show,
                (candidate, token) => _reminder.MarkFiredAsync(candidate.ItemId, candidate.Kind, candidate.At, token));
            var report = await dispatcher.DispatchAsync(scanResult.Candidates);

            if (report.HasFailures)
            {
                _log("reminder", report.Summary);
                _setDatabaseError($"部分提醒未能发出：{report.Summary}");
            }

            await RefreshTrayAttentionAsync();
        }
        catch (Exception ex)
        {
            // 兜底仍保留：托盘刷新等意外仍要有人接。
            _log("reminder", $"提醒扫描异常：{ex.Message}");
            _setDatabaseError($"提醒扫描失败：{ex.Message}");
        }
        finally
        {
            _reminderGate.Release();
        }
    }

    /// <summary>
    /// W3/W4 共用的跨日门禁：当天首个入口先检查备份，再结算周期规则。
    /// 保留旧方法名供同步调度和窗口事件调用，语义已扩展为全部每日操作。
    /// </summary>
    public Task EnsureDailyBackupAsync() => EnsureDailyOperationsAsync(CancellationToken.None);

    public async Task EnsureDailyOperationsAsync(CancellationToken cancellationToken)
    {
        if (_isStopping()) return;
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        if (_lastBackupDay != today)
            await RunBackupAsync(cancellationToken, force: false);
        if (_lastSettlementDay != today)
            await RunSettlementAsync(cancellationToken);
    }

    public async Task BackupNowAsync() => await RunBackupAsync(CancellationToken.None, force: true);

    private async Task RunBackupAsync(CancellationToken cancellationToken, bool force)
    {
        if (_isStopping() || _maintenance is null) return;
        await _backupGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping()) return;
            var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
            if (!force && _lastBackupDay == today) return;

            var result = await _maintenance.BackupAsync(cancellationToken);
            _lastBackupDay = DateOnly.FromDateTime(result.BackupAt.DateTime);
            _settings()?.ApplyBackupResult(result);
        }
        catch (Exception ex)
        {
            _settings()?.ApplyBackupFailure(ex.Message);
        }
        finally
        {
            _backupGate.Release();
        }
    }

    private async Task RunSettlementAsync(CancellationToken cancellationToken)
    {
        if (_isStopping() || _recurrenceService is null) return;
        await _settlementGate.WaitAsync(cancellationToken);
        try
        {
            if (_isStopping()) return;
            var now = TimeText.SiteNow();
            var today = DateOnly.FromDateTime(now.DateTime);
            if (_lastSettlementDay == today) return;

            var result = await _recurrenceService.SettleAsync(now, cancellationToken);
            _lastSettlementDay = today;
            foreach (var item in result.GeneratedItems)
                _showToast($"已生成周期任务：{TextUtil.FirstLine(item.Text)}");
            if (result.GeneratedCount > 0)
                await _refreshCoreAsync();
        }
        catch (Exception ex)
        {
            _setDatabaseError($"周期结算失败：{ex.Message}");
        }
        finally
        {
            _settlementGate.Release();
        }
    }

    public async Task ReconcileBackupsOnceAsync(CancellationToken cancellationToken)
    {
        if (_isStopping() || _maintenance is null) return;
        try
        {
            var result = await _maintenance.ReconcileBackupsAsync(cancellationToken);
            if (result.Backfilled > 0 || result.Cleaned > 0)
            {
                _log(
                    "backup-reconcile",
                    $"补记完成：backfilled={result.Backfilled} cleaned={result.Cleaned}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isStopping())
        {
            throw;
        }
        catch (Exception ex)
        {
            _log("backup-reconcile", $"补记异常：{ex.Message}");
        }
    }

    public async Task RefreshTrayAttentionAsync()
    {
        if (_query() is not { } query) return;
        var now = TimeText.SiteNow();
        var today = DateOnly.FromDateTime(now.DateTime);
        var items = await query.GetAllAsync();
        var attention = items.Any(item =>
            item.ItemType is "issue" or "task" &&
            item.Status != "已闭环" &&
            string.IsNullOrEmpty(item.ClosedAt) &&
            ((TimeText.DayOf(item.DueAt) is { } due && due <= today) ||
             (TimeText.Parse(item.RemindAt) is { } remind && remind <= now)));
        if (attention == _hasTrayAttention()) return;
        _applyTrayAttention(attention);
    }

    /// <summary>关停步骤「提醒扫描收尾」原样主体。</summary>
    public async Task WaitReminderGateAsync(CancellationToken cancellationToken)
    {
        await _reminderGate.WaitAsync(cancellationToken);
        _reminderGate.Release();
    }

    /// <summary>关停步骤「每日备份收尾」原样主体。</summary>
    public async Task WaitBackupGateAsync(CancellationToken cancellationToken)
    {
        await _backupGate.WaitAsync(cancellationToken);
        _backupGate.Release();
    }

    /// <summary>关停步骤「结算写入收尾」原样主体。</summary>
    public async Task WaitSettlementGateAsync(CancellationToken cancellationToken)
    {
        await _settlementGate.WaitAsync(cancellationToken);
        _settlementGate.Release();
    }
}
