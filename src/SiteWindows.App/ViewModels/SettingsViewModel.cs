using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>U8 设置与同步：真实同步结果、HKCU 自启/关窗行为、Core 备份状态。</summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly MainViewModel _host;
    private readonly AppSettingsService _settings;
    private readonly AiConfigService _aiConfig;
    private readonly SyncConfigService _syncConfig;
    private readonly SiteWindows.Core.Contracts.IAuditLogStore _auditLogStore;
    private readonly SiteWindows.Core.Contracts.IPeerDeviceService _peerDeviceService;
    private readonly PeerSyncCoordinator _peerSync;

    public SettingsViewModel(MainViewModel host, AppSettingsService settings,
        SiteWindows.Core.Contracts.IRecurrenceService recurrenceService,
        SiteWindows.Core.Contracts.IAuditLogStore auditLogStore,
        SiteWindows.Core.Contracts.IPeerDeviceService peerDeviceService,
        PeerSyncCoordinator peerSync)
    {
        _host = host;
        _settings = settings;
        _aiConfig = new AiConfigService(AppEnvironment.SyncConfigPath);
        _syncConfig = new SyncConfigService(AppEnvironment.SyncConfigPath);
        _auditLogStore = auditLogStore;
        _peerDeviceService = peerDeviceService;
        _peerSync = peerSync;
        _isAutoStartEnabled = settings.IsAutoStartEnabled;
        _exitOnClose = settings.ExitOnClose;
        _isDarkTheme = ThemeService.IsDark(settings.ThemeMode);
        _isDarkSidebar = settings.SidebarDark;
        _peerRemark = settings.PeerRemark;
        _peerRole = settings.PeerRole;
        _multiEndpointEnabled = settings.MultiEndpointEnabled;
        _syncConfigurationText = DescribeSyncConfiguration();
        SyncNowCommand = host.SyncNowCommand;
        BackupNowCommand = new RelayCommand(async _ => await host.BackupNowAsync());
        OpenWebDavConfigCommand = new RelayCommand(_ => OpenWebDavConfig());
        OpenAuditLogCommand = new RelayCommand(_ => AppInteraction.Current.ShowAuditLog(_auditLogStore, _host));
        ExchangePeerCommand = new RelayCommand(async _ => await ExchangeAsync(), _ => MultiEndpointEnabled && !IsPeerExchanging);
        SetRemotePinCommand = new RelayCommand(_ => SetRemotePin());
        ClearRemotePinCommand = new RelayCommand(_ => ClearRemotePin());
        _remoteEnabled = settings.RemoteEnabled;
        _remotePort = settings.RemotePort;
        _remoteBindMode = settings.RemoteBindMode;
        _remoteExtraHost = settings.RemoteExtraHost;
        RefreshRemoteStatus();
        Recurrence = new RecurrenceViewModel(host, recurrenceService);
        Recurrence.FormClosed += () =>
        {
            // 弹窗关闭后若 Settings 页已加载，刷新规则列表
            _ = Recurrence.LoadAsync(System.Threading.CancellationToken.None, includeSuggestion: false);
        };
        LoadAiConfiguration();
        ApplyPeerSyncStatus(peerSync.Snapshot);
        _ = LoadPeerIdentityAsync();
        _ = LoadDiagnosticsAsync();
    }

    public RecurrenceViewModel Recurrence { get; }

    private string _syncStateText = "同步未启动";
    public string SyncStateText { get => _syncStateText; private set => Set(ref _syncStateText, value); }

    private string _lastSyncText = "尚无成功记录";
    public string LastSyncText { get => _lastSyncText; private set => Set(ref _lastSyncText, value); }

    private string _syncAgeText = "—";
    public string SyncAgeText { get => _syncAgeText; private set => Set(ref _syncAgeText, value); }

    private string _syncCountText = "上行 0 · 下行 0";
    public string SyncCountText { get => _syncCountText; private set => Set(ref _syncCountText, value); }

    private string _syncFailureText = "无";
    public string SyncFailureText { get => _syncFailureText; private set => Set(ref _syncFailureText, value); }

    private string _syncHistoryText = "暂无本次运行日志";
    public string SyncHistoryText { get => _syncHistoryText; private set => Set(ref _syncHistoryText, value); }

    private bool _isSyncing;
    public bool IsSyncing
    {
        get => _isSyncing;
        private set
        {
            if (Set(ref _isSyncing, value)) Raise(nameof(CanSync));
        }
    }
    public bool CanSync => !IsSyncing;

    private string _syncConfigurationText = "";
    public string SyncConfigurationText
    {
        get => _syncConfigurationText;
        private set => Set(ref _syncConfigurationText, value);
    }

    private bool _isAutoStartEnabled;
    public bool IsAutoStartEnabled
    {
        get => _isAutoStartEnabled;
        set
        {
            if (value == _isAutoStartEnabled) return;
            SystemMessage = "";
            try
            {
                _settings.SetAutoStart(value);
                _isAutoStartEnabled = _settings.IsAutoStartEnabled;
                Raise();
                AutoStartStateText = _isAutoStartEnabled ? "已写入当前用户 Run 键" : "Run 键中无本程序项";
            }
            catch (Exception ex)
            {
                SystemMessage = $"自启设置失败：{ex.Message}";
                Raise();
            }
        }
    }

    private string _autoStartStateText = "状态以当前用户 Run 键为准";
    public string AutoStartStateText
    {
        get => _autoStartStateText;
        private set => Set(ref _autoStartStateText, value);
    }

    private bool _exitOnClose;
    public bool ExitOnClose
    {
        get => _exitOnClose;
        set
        {
            if (value == _exitOnClose) return;
            SystemMessage = "";
            try
            {
                _settings.ExitOnClose = value;
                _exitOnClose = _settings.ExitOnClose;
                Raise();
            }
            catch (Exception ex)
            {
                SystemMessage = $"关窗行为保存失败：{ex.Message}";
                Raise();
            }
        }
    }

    private bool _isDarkTheme;
    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (_isDarkTheme == value) return;
            var previousTheme = _isDarkTheme;
            var previousMode = previousTheme ? ThemeService.Dark : ThemeService.Light;
            try
            {
                var nextMode = value ? ThemeService.Dark : ThemeService.Light;
                _settings.ThemeMode = nextMode;
                ThemeService.Apply(nextMode);
                ThemeService.ApplySidebar(nextMode, _settings.SidebarDark);
                _isDarkTheme = value;
                Raise();
            }
            catch (Exception ex)
            {
                try { _settings.ThemeMode = previousMode; }
                catch { /* Preserve the previous in-memory visual state if persistence is unavailable. */ }
                _isDarkTheme = previousTheme;
                SystemMessage = $"主题设置保存失败：{ex.Message}";
                Raise();
            }
        }
    }

    private bool _isDarkSidebar;
    public bool IsDarkSidebar
    {
        get => _isDarkSidebar;
        set
        {
            if (_isDarkSidebar == value) return;
            var previous = _isDarkSidebar;
            try
            {
                _settings.SidebarDark = value;
                ThemeService.ApplySidebar(_settings.ThemeMode, value);
                _isDarkSidebar = value;
                Raise();
            }
            catch (Exception ex)
            {
                try { _settings.SidebarDark = previous; }
                catch { /* Preserve the previous in-memory visual state if persistence is unavailable. */ }
                _isDarkSidebar = previous;
                SystemMessage = $"侧栏设置保存失败：{ex.Message}";
                Raise();
            }
        }
    }

    private string _backupStateText = "正在读取备份状态…";
    public string BackupStateText { get => _backupStateText; private set => Set(ref _backupStateText, value); }

    // ── B1/R3 设置页诊断四项与日期/时刻口径 ──

    private string _schemaVersionText = "读取中…";
    public string SchemaVersionText { get => _schemaVersionText; private set => Set(ref _schemaVersionText, value); }

    public string DatabasePathText => AppEnvironment.DatabasePath;

    private string _lastBackupText = "读取中…";
    public string LastBackupText { get => _lastBackupText; private set => Set(ref _lastBackupText, value); }

    private string _lastSettlementText = "读取中…";
    public string LastSettlementText { get => _lastSettlementText; private set => Set(ref _lastSettlementText, value); }

    public string TimeSemanticsText => "计划日期按站点 +08 自然日显示；提醒时刻为 +08 时间点。";

    private string _reminderDiagnosticsText = "无";
    public string ReminderDiagnosticsText { get => _reminderDiagnosticsText; private set => Set(ref _reminderDiagnosticsText, value); }

    public string DiagnosticLogPath => DiagnosticLog.Default.CurrentPath;

    public void ApplyReminderDiagnostics(string summary) => ReminderDiagnosticsText = summary;

    /// <summary>L-11：干净扫描时复位诊断（脏行已修复后不再残留旧文案）。</summary>
    public void ClearReminderDiagnostics() => ReminderDiagnosticsText = "无";

    private string _systemMessage = "";
    public string SystemMessage { get => _systemMessage; private set => Set(ref _systemMessage, value); }

    public ICommand SyncNowCommand { get; }
    public ICommand BackupNowCommand { get; }
    public ICommand OpenWebDavConfigCommand { get; }
    public ICommand OpenAuditLogCommand { get; }
    public ICommand ExchangePeerCommand { get; }
    public ICommand SetRemotePinCommand { get; }
    public ICommand ClearRemotePinCommand { get; }

    private string _deviceId = "";
    public string DeviceId { get => _deviceId; private set => Set(ref _deviceId, value); }

    private string _peerRole = "";
    public string PeerRole
    {
        get => _peerRole;
        set
        {
            if (!Set(ref _peerRole, value)) return;
            _settings.PeerRole = value;
            _ = _host.ApplyPeerConfigurationChangedAsync();
            Raise(nameof(CanExchange));
            ((RelayCommand)ExchangePeerCommand).RaiseCanExecuteChanged();
        }
    }

    private string _peerRemark = "";
    public string PeerRemark
    {
        get => _peerRemark;
        set
        {
            if (Set(ref _peerRemark, value))
            {
                _settings.PeerRemark = value;
            }
        }
    }

    private bool _multiEndpointEnabled;
    public bool MultiEndpointEnabled
    {
        get => _multiEndpointEnabled;
        set
        {
            if (!Set(ref _multiEndpointEnabled, value)) return;
            _settings.MultiEndpointEnabled = value;
            _ = _host.ApplyPeerConfigurationChangedAsync();
            Raise(nameof(PeerSectionActive));
            Raise(nameof(CanExchange));
            ((RelayCommand)ExchangePeerCommand).RaiseCanExecuteChanged();
        }
    }

    public bool PeerSectionActive => MultiEndpointEnabled;
    public bool CanExchange => MultiEndpointEnabled && !IsPeerExchanging;

    private bool _isPeerExchanging;
    public bool IsPeerExchanging
    {
        get => _isPeerExchanging;
        private set
        {
            if (Set(ref _isPeerExchanging, value))
            {
                Raise(nameof(CanExchange));
                ((RelayCommand)ExchangePeerCommand).RaiseCanExecuteChanged();
            }
        }
    }

    private string _peerStatusText = "多端同步未启动";
    public string PeerStatusText { get => _peerStatusText; private set => Set(ref _peerStatusText, value); }

    private readonly System.Collections.ObjectModel.ObservableCollection<PeerStatusRowViewModel> _peerSummaries = new();
    public System.Collections.ObjectModel.ObservableCollection<PeerStatusRowViewModel> PeerSummaries => _peerSummaries;

    private void OpenWebDavConfig()
    {
        AppInteraction.Current.ShowWebDavConfig(_syncConfig, _host);
        SyncConfigurationText = DescribeSyncConfiguration();
    }

    private async Task LoadPeerIdentityAsync()
    {
        try
        {
            DeviceId = await _peerDeviceService.GetOrCreateDeviceIdAsync();
        }
        catch (Exception ex)
        {
            DeviceId = $"读取失败：{ex.Message}";
        }
    }

    private async Task ExchangeAsync()
    {
        if (IsPeerExchanging || string.IsNullOrWhiteSpace(DeviceId)) return;
        IsPeerExchanging = true;
        PeerStatusText = "正在发布、拉取并合并端点…";
        try
        {
            _ = await _peerSync.SyncNowAsync();
        }
        catch (Exception ex)
        {
            PeerStatusText = $"交换失败：{ex.Message}";
        }
        finally
        {
            IsPeerExchanging = false;
        }
    }

    public void ApplyPeerSyncStatus(PeerSyncSnapshot snapshot)
    {
        IsPeerExchanging = snapshot.IsRunning;
        _peerSummaries.Clear();
        foreach (var peer in snapshot.Peers)
        {
            _peerSummaries.Add(PeerStatusRowViewModel.From(peer));
        }

        PeerStatusText = snapshot.StateText switch
        {
            "多端同步正常" when snapshot.Peers.Count == 0 => "已发布本机端点，尚未发现其他端点",
            "多端同步正常" =>
                $"已合并 {snapshot.Peers.Count} 个对端 · 变更 {snapshot.AppliedCount} · 冲突 {snapshot.ConflictCount}",
            _ when !string.IsNullOrWhiteSpace(snapshot.Error) => $"{snapshot.StateText}：{snapshot.Error}",
            _ => snapshot.StateText,
        };
    }

    private string _aiBaseUrl = "";
    public string AiBaseUrl { get => _aiBaseUrl; set => Set(ref _aiBaseUrl, value); }

    private string _aiModel = "";
    public string AiModel { get => _aiModel; set => Set(ref _aiModel, value); }

    /// <summary>仅承载本次重填值；加载配置时永不赋入已存密钥。</summary>
    public string AiKeyInput { get; set; } = "";

    private bool _hasStoredAiKey;
    public bool HasStoredAiKey
    {
        get => _hasStoredAiKey;
        private set
        {
            if (Set(ref _hasStoredAiKey, value)) Raise(nameof(AiKeyPlaceholder));
        }
    }

    public string AiKeyPlaceholder => HasStoredAiKey ? "已配置" : "未配置";

    private string _aiStateText = "AI 未配置，将使用本地规则建议";
    public string AiStateText { get => _aiStateText; private set => Set(ref _aiStateText, value); }

    private bool _isAiBusy;
    public bool IsAiBusy
    {
        get => _isAiBusy;
        private set
        {
            if (Set(ref _isAiBusy, value)) Raise(nameof(IsAiIdle));
        }
    }
    public bool IsAiIdle => !IsAiBusy;

    public async Task<bool> SaveAiAsync(bool showToast = true)
    {
        if (IsAiBusy) return false;
        IsAiBusy = true;
        try
        {
            var saved = _aiConfig.Save(AiBaseUrl, AiModel, AiKeyInput);
            AiKeyInput = "";
            HasStoredAiKey = saved.HasStoredKey;
            await _host.ReloadAiClientAsync();
            AiStateText = saved.IsEnabled ? "AI 已配置" : "配置未完整，将使用本地规则建议";
            if (showToast) _host.ShowToast("AI 配置已保存");
            return true;
        }
        catch (Exception ex)
        {
            AiKeyInput = "";
            AiStateText = $"AI 配置保存失败：{SafeAiMessage(ex)}";
            return false;
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    public async Task TestAiAsync()
    {
        if (!await SaveAiAsync(showToast: false))
        {
            _host.ShowToast("AI 配置保存失败");
            return;
        }

        IsAiBusy = true;
        try
        {
            var connected = await _host.TestAiAsync();
            AiStateText = connected ? "测试成功 · AI 服务可用" : "未配置 AI，将使用本地规则建议";
            _host.ShowToast(connected ? "AI 连通测试成功" : "AI 未配置，已使用规则降级");
        }
        catch (Exception ex)
        {
            AiStateText = $"测试失败：{SafeAiMessage(ex)}";
            _host.ShowToast("AI 连通测试失败");
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    private void LoadAiConfiguration()
    {
        try
        {
            var stored = _aiConfig.Load();
            AiBaseUrl = stored.BaseUrl;
            AiModel = stored.Model;
            HasStoredAiKey = stored.HasStoredKey;
            AiStateText = stored.IsEnabled ? "AI 已配置" : "AI 未配置，将使用本地规则建议";
        }
        catch (Exception ex)
        {
            AiStateText = $"AI 配置读取失败：{SafeAiMessage(ex)}";
        }
    }

    private static string SafeAiMessage(Exception ex) => ex switch
    {
        JsonException => "config.json 格式无效",
        UnauthorizedAccessException => "无权访问 config.json",
        IOException => "config.json 暂时无法写入",
        _ => ex.Message,
    };

    public void ApplySyncStatus(SyncStatusSnapshot snapshot)
    {
        IsSyncing = snapshot.IsSyncing;
        SyncStateText = snapshot.StateText;
        LastSyncText = snapshot.LastSuccessAt is { } success
            ? success.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "尚无成功记录";
        SyncAgeText = snapshot.LastSuccessAt is { } at ? DescribeAge(TimeText.SiteNow() - at) : "—";
        SyncCountText = $"上行 {snapshot.InboundCount} · 下行 {snapshot.OutboundCount}";
        SyncFailureText = string.IsNullOrWhiteSpace(snapshot.FailureDetails) ? "无" : snapshot.FailureDetails;
        SyncHistoryText = string.IsNullOrWhiteSpace(snapshot.HistoryText) ? "暂无本次运行日志" : snapshot.HistoryText;
    }

    public void ApplySyncUnavailable(string reason)
    {
        IsSyncing = false;
        SyncStateText = "同步未启动";
        SyncFailureText = reason;
    }

    public void ApplyBackupStatus(BackupStatus status)
    {
        BackupStateText = status.LastBackupAt is { } at
            ? $"最近 {at:yyyy-MM-dd HH:mm:ss} · 共 {status.ExistingCount} 份"
            : $"尚无备份 · 共 {status.ExistingCount} 份";
    }

    public void ApplyBackupResult(BackupResult result)
    {
        BackupStateText = $"最近 {result.BackupAt:yyyy-MM-dd HH:mm:ss} · 共 {result.BackupCount} 份";
        if (SystemMessage.StartsWith("备份失败：", StringComparison.Ordinal)) SystemMessage = "";
    }

    public void ApplyBackupFailure(string message) => SystemMessage = $"备份失败：{message}";

    /// <summary>B1/R3：schema/最近结算日由 Core 只读诊断服务提供；最近备份复用维护服务。</summary>
    private async Task LoadDiagnosticsAsync()
    {
        try
        {
            var factory = new SiteWindowsCoreFactory();
            var snapshot = await factory
                .OpenSettingsDiagnosticsService(AppEnvironment.DatabasePath)
                .GetAsync();
            SchemaVersionText = string.IsNullOrWhiteSpace(snapshot.SchemaVersion)
                ? "未知"
                : snapshot.SchemaVersion;
            LastSettlementText = snapshot.LastSettlementAt is { } settled
                ? TimeText.PlannedDateText(settled.ToString("O", CultureInfo.InvariantCulture))
                : "尚无";
            var backup = await factory
                .OpenMaintenanceService(AppEnvironment.DatabasePath)
                .LastBackupAsync();
            LastBackupText = backup.LastBackupAt is { } backupAt
                ? $"{backupAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} · 共 {backup.ExistingCount} 份"
                : $"尚无备份 · 共 {backup.ExistingCount} 份";
        }
        catch (Exception ex)
        {
            SchemaVersionText = "读取失败";
            LastSettlementText = "读取失败";
            LastBackupText = $"读取失败：{ex.Message}";
        }
    }

    public void RefreshRegistryState()
    {
        _isAutoStartEnabled = _settings.IsAutoStartEnabled;
        _exitOnClose = _settings.ExitOnClose;
        AutoStartStateText = _isAutoStartEnabled ? "已写入当前用户 Run 键" : "Run 键中无本程序项";
        Raise(nameof(IsAutoStartEnabled));
        Raise(nameof(ExitOnClose));
        _remoteEnabled = _settings.RemoteEnabled;
        _remotePort = _settings.RemotePort;
        _remoteBindMode = _settings.RemoteBindMode;
        _remoteExtraHost = _settings.RemoteExtraHost;
        Raise(nameof(RemoteEnabled));
        Raise(nameof(RemotePort));
        Raise(nameof(RemoteBindMode));
        Raise(nameof(IsRemoteBindLoopback));
        Raise(nameof(IsRemoteBindTailscale));
        Raise(nameof(RemoteExtraHost));
        Raise(nameof(RemoteHasPin));
        RefreshRemoteStatus();
    }

    private bool _remoteEnabled;
    public bool RemoteEnabled
    {
        get => _remoteEnabled;
        set
        {
            if (value && !RemoteAccessCredential.HasPin)
            {
                RemoteStatusText = "\u8bf7\u5148\u8bbe\u7f6e\u8bbf\u95ee\u53e3\u4ee4";
                return;
            }
            if (value == _remoteEnabled) return;
            _settings.RemoteEnabled = value;
            _remoteEnabled = value;
            Raise();
            RefreshRemoteStatus();
            if (value)
                _ = ApplyRemoteTransitionAsync(() => RemoteHost.StartIfConfiguredAsync(_host));
            else
                _ = ApplyRemoteTransitionAsync(RemoteHost.StopAsync);
        }
    }

    private int _remotePort = 5090;
    public int RemotePort
    {
        get => _remotePort;
        set
        {
            if (value == _remotePort) return;
            if (value is < 1024 or > 65535)
            {
                RemoteStatusText = "\u7aef\u53e3\u987b\u5728 1024-65535";
                return;
            }
            _settings.RemotePort = value;
            _remotePort = value;
            Raise();
            _ = ApplyRemoteTransitionAsync(() => RemoteHost.RestartIfRunningAsync(_host));
        }
    }

    private RemoteBindMode _remoteBindMode;
    public RemoteBindMode RemoteBindMode
    {
        get => _remoteBindMode;
        set
        {
            if (value == _remoteBindMode) return;
            _settings.RemoteBindMode = value;
            _remoteBindMode = value;
            Raise();
            Raise(nameof(IsRemoteBindLoopback));
            Raise(nameof(IsRemoteBindTailscale));
            _ = ApplyRemoteTransitionAsync(() => RemoteHost.RestartIfRunningAsync(_host));
        }
    }

    public bool IsRemoteBindLoopback => _remoteBindMode == RemoteBindMode.LoopbackOnly;
    public bool IsRemoteBindTailscale => _remoteBindMode == RemoteBindMode.Tailscale;

    public void SetRemoteBindLoopback() => RemoteBindMode = RemoteBindMode.LoopbackOnly;
    public void SetRemoteBindTailscale() => RemoteBindMode = RemoteBindMode.Tailscale;

    private string _remoteExtraHost = "";
    public string RemoteExtraHost
    {
        get => _remoteExtraHost;
        set
        {
            var trimmed = (value ?? "").Trim();
            if (trimmed == _remoteExtraHost) return;
            _settings.RemoteExtraHost = trimmed;
            _remoteExtraHost = trimmed;
            Raise();
            _ = ApplyRemoteTransitionAsync(() => RemoteHost.RestartIfRunningAsync(_host));
        }
    }

    private string _remoteBoundAddressesText = "";
    public string RemoteBoundAddressesText
    {
        get => _remoteBoundAddressesText;
        private set => Set(ref _remoteBoundAddressesText, value);
    }

    public bool RemoteHasPin => RemoteAccessCredential.HasPin;

    private string _remoteStatusText = "";
    public string RemoteStatusText { get => _remoteStatusText; private set => Set(ref _remoteStatusText, value); }

    private string _remotePinDraft = "";
    public string RemotePinDraft { set => _remotePinDraft = value ?? ""; }

    private void SetRemotePin()
    {
        try
        {
            RemoteAccessCredential.SetPin(_remotePinDraft);
            _remotePinDraft = "";
            Raise(nameof(RemoteHasPin));
            RefreshRemoteStatus();
        }
        catch (ArgumentException)
        {
            RemoteStatusText = "\u53e3\u4ee4\u81f3\u5c11 6 \u4f4d";
        }
    }

    private void ClearRemotePin()
    {
        RemoteAccessCredential.ClearPin();
        if (_remoteEnabled)
        {
            _settings.RemoteEnabled = false;
            _remoteEnabled = false;
            Raise(nameof(RemoteEnabled));
        }
        Raise(nameof(RemoteHasPin));
        RefreshRemoteStatus();
        _ = ApplyRemoteTransitionAsync(RemoteHost.StopAsync);
    }

    private async Task ApplyRemoteTransitionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("remote", "\u8fdc\u7a0b\u5bbf\u4e3b\u542f\u52a8\u5931\u8d25\uff1a" + ex.Message);
            RemoteStatusText = "\u8fdc\u7a0b\u5bbf\u4e3b\u542f\u52a8\u5931\u8d25\uff1a" + ex.Message;
            RemoteBoundAddressesText = "\u672a\u76d1\u542c";
            return;
        }
        RefreshRemoteStatus();
    }

    private void RefreshRemoteStatus()
    {
        RemoteBoundAddressesText = RemoteHost.Instance is { } bound
            ? bound.BoundAddressesText
            : "\u672c\u673a 127.0.0.1:" + _remotePort;
        if (!RemoteAccessCredential.HasPin)
            RemoteStatusText = "\u672a\u8bbe\u53e3\u4ee4";
        else if (RemoteHost.Instance is { } live)
            RemoteStatusText = live.DetectStatusText;
        else if (_remoteEnabled)
            RemoteStatusText = "\u5df2\u542f\u7528 http://127.0.0.1:" + _remotePort;
        else
            RemoteStatusText = "\u672a\u542f\u7528";
    }

    private static string DescribeAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero) return "刚刚";
        if (age.TotalDays >= 1) return $"{(int)age.TotalDays} 天前";
        if (age.TotalHours >= 1) return $"{(int)age.TotalHours} 小时前";
        return $"{Math.Max(0, (int)age.TotalMinutes)} 分钟前";
    }

    private static string DescribeSyncConfiguration()
    {
        if (string.IsNullOrWhiteSpace(AppEnvironment.SyncConfigPath) || !File.Exists(AppEnvironment.SyncConfigPath))
            return "未找到同步配置";
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(AppEnvironment.SyncConfigPath));
            if (!document.RootElement.TryGetProperty("webdav", out var webDav) ||
                webDav.ValueKind != JsonValueKind.Object)
                return "本地目录同步 · WebDAV 未配置";
            var enabled = webDav.TryGetProperty("enabled", out var enabledValue) &&
                          enabledValue.ValueKind is JsonValueKind.True && enabledValue.GetBoolean();
            if (!enabled) return "本地目录同步 · WebDAV 未启用";
            var hasCredential = HasText(webDav, "username") && HasText(webDav, "password");
            return hasCredential ? "WebDAV 已启用 · 凭据已配置" : "WebDAV 已启用 · 凭据未完整配置";
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return ex is JsonException ? "同步配置无法解析" : "同步配置读取失败";
        }
    }

    private static bool HasText(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());
}

public sealed record PeerStatusRowViewModel(
    string DeviceId,
    string LastMergedText,
    int AppliedCount,
    int ConflictCount,
    string StateText)
{
    public static PeerStatusRowViewModel From(PeerC2CPeerResult peer)
    {
        if (!peer.Succeeded)
        {
            return new PeerStatusRowViewModel(
                peer.DeviceId,
                "—",
                0,
                0,
                $"失败：{peer.Error}");
        }

        return new PeerStatusRowViewModel(
            peer.DeviceId,
            peer.Merge.MergedAt == default
                ? "—"
                : peer.Merge.MergedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            peer.Merge.AppliedCount,
            peer.Merge.ConflictCount,
            peer.Merge.Skipped ? "无新变更" : "合并完成");
    }
}
