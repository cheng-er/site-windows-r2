using System.Globalization;
using Microsoft.Win32;

namespace SiteWindows.App.Services;

public sealed record StoredSyncState(
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? FailureSinceAt,
    int InboundCount,
    int OutboundCount,
    string LastFailure,
    SyncAttemptOutcome LastOutcome);

/// <summary>
/// W3-F 电脑本地设置。事项数据仍只经 Core；这里只保存桌面行为、同步展示状态，
/// 自启状态则始终以 HKCU Run 键的实际值为准。
/// </summary>
public sealed class AppSettingsService
{
    public static string RunValueName
    {
        get
        {
            var suffix = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
            return string.IsNullOrEmpty(suffix) ? "SiteWindows" : "SiteWindows." + suffix;
        }
    }

    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal static string AppKeyPath
    {
        get
        {
            var suffix = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
            return string.IsNullOrEmpty(suffix)
                ? @"Software\SiteWindows"
                : @"Software\SiteWindows\Instances\" + suffix;
        }
    }

    internal static string SyncKeyPath => $@"{AppKeyPath}\SyncSources\{AppEnvironment.SyncSourceToken}";
    internal static string DataSourceKeyPath => $@"{AppKeyPath}\DataSources\{AppEnvironment.DataSourceToken}";

    public bool ExitOnClose
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return Convert.ToInt32(key?.GetValue("ExitOnClose") ?? 0, CultureInfo.InvariantCulture) == 1;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("ExitOnClose", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public string ThemeMode
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return ThemeService.Normalize(key?.GetValue("ThemeMode") as string);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("ThemeMode", ThemeService.Normalize(value), RegistryValueKind.String);
        }
    }

    public bool SidebarDark
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            var stored = key?.GetValue("SidebarDark") as string;
            return stored is not null && !string.Equals(stored, "off", StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("SidebarDark", value ? "on" : "off", RegistryValueKind.String);
        }
    }

    public bool IsAutoStartEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string command && !string.IsNullOrWhiteSpace(command);
        }
    }

    public string AutoStartCommand
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) as string ?? "";
        }
    }

    public void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (enabled)
        {
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法确定当前程序路径，未写入自启。 ");
            var command = $"\"{executable}\" --background --db \"{AppEnvironment.DatabasePath}\"";
            if (!string.IsNullOrWhiteSpace(AppEnvironment.SyncConfigPath))
                command += $" --sync-config \"{AppEnvironment.SyncConfigPath}\"";
            key.SetValue(RunValueName, command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }

    public bool AreObligationsIgnored(DateOnly day)
    {
        using var key = Registry.CurrentUser.OpenSubKey(DataSourceKeyPath, writable: false);
        return string.Equals(
            key?.GetValue("IgnoredObligationDay") as string,
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    public void IgnoreObligations(DateOnly day)
    {
        using var key = Registry.CurrentUser.CreateSubKey(DataSourceKeyPath, writable: true);
        key.SetValue(
            "IgnoredObligationDay",
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            RegistryValueKind.String);
    }

    public string PeerRole
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return (key?.GetValue("PeerRole") as string ?? "").Trim();
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("PeerRole", value ?? "", RegistryValueKind.String);
        }
    }

    public string PeerRemark
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return (key?.GetValue("PeerRemark") as string ?? "").Trim();
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("PeerRemark", value ?? "", RegistryValueKind.String);
        }
    }

    public bool MultiEndpointEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return Convert.ToInt32(key?.GetValue("MultiEndpointEnabled") ?? 0, CultureInfo.InvariantCulture) == 1;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("MultiEndpointEnabled", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public bool RemoteEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return Convert.ToInt32(key?.GetValue("RemoteEnabled") ?? 0, CultureInfo.InvariantCulture) == 1;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("RemoteEnabled", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    public int RemotePort
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            var stored = key?.GetValue("RemotePort");
            if (stored is int i && i is >= 1024 and <= 65535) return i;
            if (stored is not null &&
                int.TryParse(Convert.ToString(stored, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed is >= 1024 and <= 65535)
                return parsed;
            return 5090;
        }
        set
        {
            if (value is < 1024 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(value));
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("RemotePort", value, RegistryValueKind.DWord);
        }
    }

    public RemoteBindMode RemoteBindMode
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            var stored = Convert.ToInt32(key?.GetValue("RemoteBindMode") ?? 0, CultureInfo.InvariantCulture);
            return stored == (int)RemoteBindMode.Tailscale ? RemoteBindMode.Tailscale : RemoteBindMode.LoopbackOnly;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("RemoteBindMode", (int)value, RegistryValueKind.DWord);
        }
    }

    public string RemoteExtraHost
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, writable: false);
            return (key?.GetValue("RemoteExtraHost") as string ?? "").Trim();
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, writable: true);
            key.SetValue("RemoteExtraHost", (value ?? "").Trim(), RegistryValueKind.String);
        }
    }

    public StoredSyncState LoadSyncState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(SyncKeyPath, writable: false);
        var lastSuccess = ParseTime(key?.GetValue("LastSyncSuccess") as string);
        var lastAttempt = ParseTime(key?.GetValue("LastSyncAttempt") as string);
        var failure = key?.GetValue("LastSyncFailure") as string ?? "";
        var outcome = ParseOutcome(
            key?.GetValue("LastSyncOutcome") as string,
            lastSuccess,
            lastAttempt,
            failure);
        var failureSince = ParseTime(key?.GetValue("LastSyncFailureSince") as string);
        if (failureSince is null && outcome is SyncAttemptOutcome.Partial or SyncAttemptOutcome.Failed)
            failureSince = lastSuccess ?? lastAttempt;
        return new StoredSyncState(
            lastSuccess,
            lastAttempt,
            failureSince,
            ReadInt(key, "LastSyncInbound"),
            ReadInt(key, "LastSyncOutbound"),
            failure,
            outcome);
    }

    public void SaveSyncSuccess(DateTimeOffset at, int inboundCount, int outboundCount)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SyncKeyPath, writable: true);
        var timestamp = at.ToString("O", CultureInfo.InvariantCulture);
        key.SetValue("LastSyncSuccess", timestamp, RegistryValueKind.String);
        key.SetValue("LastSyncAttempt", timestamp, RegistryValueKind.String);
        key.SetValue("LastSyncInbound", inboundCount, RegistryValueKind.DWord);
        key.SetValue("LastSyncOutbound", outboundCount, RegistryValueKind.DWord);
        key.SetValue("LastSyncFailure", "", RegistryValueKind.String);
        key.SetValue("LastSyncFailureSince", "", RegistryValueKind.String);
        key.SetValue("LastSyncOutcome", SyncAttemptOutcome.Success.ToString(), RegistryValueKind.String);
    }

    public void SaveSyncPartial(
        DateTimeOffset at,
        int inboundCount,
        int outboundCount,
        string detail,
        DateTimeOffset failureSince)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SyncKeyPath, writable: true);
        key.SetValue("LastSyncAttempt", at.ToString("O", CultureInfo.InvariantCulture), RegistryValueKind.String);
        key.SetValue("LastSyncInbound", inboundCount, RegistryValueKind.DWord);
        key.SetValue("LastSyncOutbound", outboundCount, RegistryValueKind.DWord);
        key.SetValue("LastSyncFailure", detail, RegistryValueKind.String);
        key.SetValue("LastSyncFailureSince", failureSince.ToString("O", CultureInfo.InvariantCulture), RegistryValueKind.String);
        key.SetValue("LastSyncOutcome", SyncAttemptOutcome.Partial.ToString(), RegistryValueKind.String);
    }

    public void SaveSyncFailure(DateTimeOffset at, string detail, DateTimeOffset failureSince)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SyncKeyPath, writable: true);
        key.SetValue("LastSyncAttempt", at.ToString("O", CultureInfo.InvariantCulture), RegistryValueKind.String);
        key.SetValue("LastSyncFailure", detail, RegistryValueKind.String);
        key.SetValue("LastSyncFailureSince", failureSince.ToString("O", CultureInfo.InvariantCulture), RegistryValueKind.String);
        key.SetValue("LastSyncOutcome", SyncAttemptOutcome.Failed.ToString(), RegistryValueKind.String);
    }

    private static int ReadInt(RegistryKey? key, string name) =>
        Convert.ToInt32(key?.GetValue(name) ?? 0, CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static SyncAttemptOutcome ParseOutcome(
        string? value,
        DateTimeOffset? lastSuccess,
        DateTimeOffset? lastAttempt,
        string failure)
    {
        if (Enum.TryParse<SyncAttemptOutcome>(value, ignoreCase: true, out var parsed)) return parsed;
        if (string.IsNullOrWhiteSpace(failure))
            return lastSuccess is null ? SyncAttemptOutcome.None : SyncAttemptOutcome.Success;
        return lastSuccess is not null && lastAttempt == lastSuccess
            ? SyncAttemptOutcome.Partial
            : SyncAttemptOutcome.Failed;
    }
}
