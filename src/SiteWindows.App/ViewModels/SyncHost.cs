using System.IO;
using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>
/// R7：同步宿主 —— 手机 03 通道（SyncCoordinator）与电脑间 C2C（PeerSyncCoordinator）编排。
/// 从 MainViewModel 纯移动而来；UI 桥（快照应用/提示/刷新/设置页状态）全部经回调回主壳，
/// gate 获取/释放配对与原顺序逐字不变。
/// </summary>
internal sealed class SyncHost
{
    private readonly Func<bool> _isStopping;
    private readonly AppSettingsService _appSettings;
    private readonly Action<SyncStatusSnapshot> _applySnapshot;
    private readonly Action<string> _applySyncUnavailableToSettings;
    private readonly Action<PeerSyncSnapshot> _applyPeerSyncStatusToSettings;
    private readonly Func<Task> _ensureDailyBackupAsync;
    private readonly Func<Task> _refreshCoreAsync;
    private readonly Action<string> _showToast;
    private readonly Func<WorkbenchViewModel?> _workbench;
    private readonly Action<string, string> _log;
    private readonly Action _progressRefreshImportPermission;

    private readonly SemaphoreSlim _syncConfigurationGate = new(1, 1);
    private SyncCoordinator? _sync;
    private bool _syncWasRunning;
    private PeerSyncCoordinator? _peerSync;
    private bool _peerSyncWasRunning;

    public SyncHost(
        Func<bool> isStopping,
        AppSettingsService appSettings,
        Action<SyncStatusSnapshot> applySnapshot,
        Action<string> applySyncUnavailableToSettings,
        Action<PeerSyncSnapshot> applyPeerSyncStatusToSettings,
        Func<Task> ensureDailyBackupAsync,
        Func<Task> refreshCoreAsync,
        Action<string> showToast,
        Func<WorkbenchViewModel?> workbench,
        Action<string, string> log,
        Action progressRefreshImportPermission)
    {
        _isStopping = isStopping;
        _appSettings = appSettings;
        _applySnapshot = applySnapshot;
        _applySyncUnavailableToSettings = applySyncUnavailableToSettings;
        _applyPeerSyncStatusToSettings = applyPeerSyncStatusToSettings;
        _ensureDailyBackupAsync = ensureDailyBackupAsync;
        _refreshCoreAsync = refreshCoreAsync;
        _showToast = showToast;
        _workbench = workbench;
        _log = log;
        _progressRefreshImportPermission = progressRefreshImportPermission;
    }

    public void AttachPeerSync(PeerSyncCoordinator peerSync)
    {
        _peerSync = peerSync;
        _peerSync.StatusChanged += OnPeerSyncStatusChanged;
    }

    /// <summary>InitializeAsync 的同步启动块原样移动：手机调度按角色配置，C2C 恒启动。</summary>
    public void Start(ISiteWindowsCoreFactory factory)
    {
        if (PeerSyncCoordinator.ShouldRunPhoneSync(
                _appSettings.MultiEndpointEnabled,
                _appSettings.PeerRole))
        {
            ConfigureSync(factory);
        }
        else
        {
            ApplySyncUnavailable("从机角色只运行电脑间同步；手机 03 通道由主机独占。");
        }
        _peerSync?.Start();
    }

    private void ConfigureSync(ISiteWindowsCoreFactory factory)
    {
        if (AppEnvironment.SimulateStaleSync)
        {
            var simulatedAt = TimeText.SiteNow().AddDays(-2).AddHours(-3);
            var simulated = new SyncStatusSnapshot(
                false,
                "同步已断流",
                SyncAttemptOutcome.Failed,
                simulatedAt,
                simulatedAt,
                simulatedAt,
                12,
                4,
                "最近一次连接失败：验收副本模拟断流。",
                "08-06 09:20 同步轮次失败。");
            _applySnapshot(simulated);
            return;
        }

        if (string.IsNullOrWhiteSpace(AppEnvironment.SyncConfigPath) ||
            !File.Exists(AppEnvironment.SyncConfigPath))
        {
            ApplySyncUnavailable($"未找到配置：{AppEnvironment.SyncConfigPath}");
            return;
        }

        try
        {
            var inner = factory.CreateSyncServiceFromConfig(
                AppEnvironment.DatabasePath,
                AppEnvironment.SyncConfigPath);
            _sync = new SyncCoordinator(factory, inner, _appSettings, _ => _ensureDailyBackupAsync());
            _sync.StatusChanged += OnSyncStatusChanged;
            _applySnapshot(_sync.Snapshot);
            _sync.Start();
        }
        catch (Exception ex)
        {
            ApplySyncUnavailable(ex.Message);
        }
    }

    private void ApplySyncUnavailable(string reason)
    {
        var stored = _appSettings.LoadSyncState();
        var hasHistory = stored.LastSuccessAt is not null ||
                         stored.LastAttemptAt is not null ||
                         stored.FailureSinceAt is not null;
        var snapshot = new SyncStatusSnapshot(
            false,
            "同步未配置",
            hasHistory ? SyncAttemptOutcome.Failed : SyncAttemptOutcome.None,
            stored.LastSuccessAt,
            stored.LastAttemptAt,
            stored.FailureSinceAt,
            stored.InboundCount,
            stored.OutboundCount,
            reason,
            "");
        _applySnapshot(snapshot);
        _applySyncUnavailableToSettings(reason);
    }

    private void OnSyncStatusChanged(SyncStatusSnapshot snapshot)
    {
        System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var completedThisRun = _syncWasRunning && !snapshot.IsSyncing &&
                                   snapshot.LastOutcome is SyncAttemptOutcome.Success or SyncAttemptOutcome.Partial;
            _syncWasRunning = snapshot.IsSyncing;
            _applySnapshot(snapshot);
            if (completedThisRun)
                _ = RefreshAfterSyncAsync();
        });
    }

    private async Task RefreshAfterSyncAsync()
    {
        await _refreshCoreAsync();
        if (_workbench() is { } workbench)
            await workbench.LoadObligationSuggestionsAsync(CancellationToken.None);
    }

    /// <summary>重配置手机同步时使用的工厂（InitializeAsync 注入）。</summary>
    public ISiteWindowsCoreFactory? CoreFactory { get; set; }

    public async Task ApplyPeerConfigurationChangedAsync()
    {
        _progressRefreshImportPermission();
        if (_peerSync is null || _isStopping()) return;
        var enabled = _appSettings.MultiEndpointEnabled;
        var role = _appSettings.PeerRole;

        // Turning the feature off must cancel C2C first. Entering secondary mode must stop the
        // phone scheduler before waking C2C, so a secondary never performs a 03 file operation.
        if (!enabled) _peerSync.NotifyConfigurationChanged();

        // D7：无界 WaitAsync 替换为有限等待；超时不持有 gate，绝不 Release。
        var waiter = new SyncConfigurationGateWaiter(
            _syncConfigurationGate,
            TimeSpan.FromSeconds(2),
            message => _log("sync", message));
        if (!await waiter.TryAcquireAsync())
        {
            return;
        }

        try
        {
            if (_isStopping()) return;
            if (PeerSyncCoordinator.ShouldRunPhoneSync(enabled, role))
            {
                if (_sync is null && CoreFactory is { } coreFactory) ConfigureSync(coreFactory);
            }
            else
            {
                await StopPhoneSyncAsync();
                ApplySyncUnavailable("从机角色只运行电脑间同步；手机 03 通道由主机独占。");
            }
        }
        finally
        {
            _syncConfigurationGate.Release();
        }

        if (enabled) _peerSync.NotifyConfigurationChanged();
    }

    private async Task StopPhoneSyncAsync()
    {
        if (_sync is null) return;
        _sync.StatusChanged -= OnSyncStatusChanged;
        await _sync.DisposeAsync();
        _sync = null;
        _syncWasRunning = false;
    }

    private void OnPeerSyncStatusChanged(PeerSyncSnapshot snapshot)
    {
        System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var completedWithChanges = _peerSyncWasRunning
                                       && !snapshot.IsRunning
                                       && snapshot.AppliedCount > 0
                                       && string.IsNullOrWhiteSpace(snapshot.Error);
            _peerSyncWasRunning = snapshot.IsRunning;
            _applyPeerSyncStatusToSettings(snapshot);
            if (completedWithChanges) _ = RefreshAfterPeerMergeAsync();
        });
    }

    private async Task RefreshAfterPeerMergeAsync()
    {
        await _refreshCoreAsync();
        _showToast("多端数据已合并");
    }

    public async Task<SyncAttemptOutcome> SyncNowWithOutcomeAsync()
    {
        await _ensureDailyBackupAsync();
        if (_isStopping()) return SyncAttemptOutcome.None;
        if (_sync is null)
        {
            _showToast("同步未配置，请到设置与同步页检查配置");
            return SyncAttemptOutcome.None;
        }

        try
        {
            await _sync.SyncNowAsync();
            var outcome = _sync.Snapshot.LastOutcome;
            _showToast(outcome == SyncAttemptOutcome.Success
                ? "同步完成"
                : "同步完成，含失败项，详情见设置与同步页");
            return outcome;
        }
        catch (OperationCanceledException)
        {
            // 退出过程中取消，不显示误导性失败。
            return SyncAttemptOutcome.None;
        }
        catch
        {
            _showToast("同步失败，详情见设置与同步页");
            return SyncAttemptOutcome.Failed;
        }
    }

    /// <summary>关停步骤「手机同步停止」原样主体（含 gate 获取/释放配对）。</summary>
    public async Task StopPhoneSyncWithGateAsync(CancellationToken cancellationToken)
    {
        await _syncConfigurationGate.WaitAsync(cancellationToken);
        try
        {
            await StopPhoneSyncAsync();
        }
        finally
        {
            _syncConfigurationGate.Release();
        }
    }

    /// <summary>关停步骤「电脑间同步停止」原样主体。</summary>
    public async Task StopPeerSyncAsync()
    {
        if (_peerSync is null) return;
        _peerSync.StatusChanged -= OnPeerSyncStatusChanged;
        await _peerSync.DisposeAsync();
        _peerSync = null;
    }
}
