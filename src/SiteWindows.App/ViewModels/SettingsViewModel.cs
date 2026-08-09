using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>U8 设置与同步：真实同步结果、HKCU 自启/关窗行为、Core 备份状态。</summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly MainViewModel _host;
    private readonly AppSettingsService _settings;

    public SettingsViewModel(MainViewModel host, AppSettingsService settings)
    {
        _host = host;
        _settings = settings;
        _isAutoStartEnabled = settings.IsAutoStartEnabled;
        _exitOnClose = settings.ExitOnClose;
        SyncConfigurationText = DescribeSyncConfiguration();
        SyncNowCommand = host.SyncNowCommand;
        BackupNowCommand = new RelayCommand(async _ => await host.BackupNowAsync());
    }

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

    public string SyncConfigurationText { get; }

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

    private string _backupStateText = "正在读取备份状态…";
    public string BackupStateText { get => _backupStateText; private set => Set(ref _backupStateText, value); }

    private string _systemMessage = "";
    public string SystemMessage { get => _systemMessage; private set => Set(ref _systemMessage, value); }

    public ICommand SyncNowCommand { get; }
    public ICommand BackupNowCommand { get; }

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

    public void RefreshRegistryState()
    {
        _isAutoStartEnabled = _settings.IsAutoStartEnabled;
        _exitOnClose = _settings.ExitOnClose;
        AutoStartStateText = _isAutoStartEnabled ? "已写入当前用户 Run 键" : "Run 键中无本程序项";
        Raise(nameof(IsAutoStartEnabled));
        Raise(nameof(ExitOnClose));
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
