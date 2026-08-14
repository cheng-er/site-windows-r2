using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// 运行环境：数据库路径解析（--db 参数 &gt; SITE_WINDOWS_DB 环境变量 &gt; 开发机默认路径）
/// 与启动参数（--width/--height/--page，供验收截图用）。
/// </summary>
public static class AppEnvironment
{
    public static string DatabasePath { get; }
    /// <summary>未指定 --db / SITE_WINDOWS_DB 时为 true，供缺库防呆区分显式覆盖。</summary>
    public static bool UsedDefaultDatabasePath { get; }
    /// <summary>通知与当前数据集绑定的稳定指纹，防止旧通知跨副本误写。</summary>
    public static string DataSourceToken { get; }
    /// <summary>同步状态按数据库与配置路径隔离，副本走查不会覆盖生产状态。</summary>
    public static string SyncSourceToken { get; }
    public static string DataDirectory { get; }
    public static int? WindowWidth { get; }
    public static int? WindowHeight { get; }
    public static string? InitialPage { get; }
    public static string? InitialSearch { get; }
    public static string? InitialDay { get; }
    public static bool OpenFirstCard { get; }
    /// <summary>验收截图（F3）：初始化后自动打开指定弹窗（new/close/promote/complete/postpone）。</summary>
    public static string? InitialDialog { get; }
    /// <summary>验收截图：配合 --dialog new 预选旧 issue/task/note 或五类 canonical type。</summary>
    public static string? DialogType { get; }
    /// <summary>验收截图：初始化后把当前页滚到底部（工作台底部三卡）。</summary>
    public static bool ScrollBottom { get; }
    public static bool MaximizeWindow { get; }
    public static string? DialogText { get; }
    public static bool DemoObligation { get; }
    public static bool SimulateCrossDayOperation { get; }
    /// <summary>开机自启入口：仅启动托盘，不主动展示主窗。</summary>
    public static bool StartInBackground { get; }
    /// <summary>同步配置：命令行 / 环境变量 / 数据库同项目 app/config.json。</summary>
    public static string SyncConfigPath { get; }
    /// <summary>W3-F 验收：强制显示断流红条，且不启动自动同步覆盖模拟态。</summary>
    public static bool SimulateStaleSync { get; }
    /// <summary>W3-F 验收：主动弹一条 prepare/due 原生通知，不改 reminder_fired。</summary>
    public static string? DemoToastKind { get; }
    public static string? DemoItemId { get; }

    static AppEnvironment()
    {
        var args = Environment.GetCommandLineArgs();
        string? db = null;
        string? syncConfig = null;
        for (var i = 1; i < args.Length; i++)
        {
            var next = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--db" when next is not null: db = next; i++; break;
                case "--width" when next is not null && int.TryParse(next, out var w): WindowWidth = w; i++; break;
                case "--height" when next is not null && int.TryParse(next, out var h): WindowHeight = h; i++; break;
                case "--page" when next is not null: InitialPage = next; i++; break;
                case "--search" when next is not null: InitialSearch = next; i++; break;
                case "--day" when next is not null: InitialDay = next; i++; break;
                case "--open-first": OpenFirstCard = true; break;
                case "--dialog" when next is not null: InitialDialog = next; i++; break;
                case "--dialog-type" when next is not null: DialogType = next; i++; break;
                case "--scroll-bottom": ScrollBottom = true; break;
                case "--maximize": MaximizeWindow = true; break;
                case "--dialog-text" when next is not null: DialogText = next; i++; break;
                case "--demo-obligation": DemoObligation = true; break;
                case "--simulate-cross-day-operation": SimulateCrossDayOperation = true; break;
                case "--background": StartInBackground = true; break;
                case "--sync-config" when next is not null: syncConfig = next; i++; break;
                case "--simulate-stale-sync": SimulateStaleSync = true; break;
                case "--demo-toast" when next is not null: DemoToastKind = next; i++; break;
                case "--demo-item-id" when next is not null: DemoItemId = next; i++; break;
            }
        }

        db ??= Environment.GetEnvironmentVariable("SITE_WINDOWS_DB");
        UsedDefaultDatabasePath = string.IsNullOrWhiteSpace(db);
        if (UsedDefaultDatabasePath)
        {
            db = DatabasePathPolicy.DefaultDatabasePath;
        }
        DatabasePath = Path.GetFullPath(db!);
        var canonicalDatabasePath = DatabasePath
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        DataSourceToken = ComputeToken(canonicalDatabasePath);
        DataDirectory = Path.GetDirectoryName(DatabasePath)!;

        syncConfig ??= Environment.GetEnvironmentVariable("SITE_WINDOWS_SYNC_CONFIG");
        if (string.IsNullOrWhiteSpace(syncConfig))
        {
            var projectRoot = Directory.GetParent(DataDirectory)?.FullName;
            var besideDatabaseProject = projectRoot is null
                ? Path.Combine(DataDirectory, "config.json")
                : Path.Combine(projectRoot, "app", "config.json");
            var besideExe = Path.Combine(AppContext.BaseDirectory, "config.json");
            syncConfig = File.Exists(besideExe) ? besideExe : besideDatabaseProject;
        }
        SyncConfigPath = string.IsNullOrWhiteSpace(syncConfig)
            ? ""
            : Path.GetFullPath(syncConfig);
        var canonicalSyncConfigPath = SyncConfigPath
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        SyncSourceToken = ComputeToken($"{canonicalDatabasePath}\n{canonicalSyncConfigPath}");
    }

    private static string ComputeToken(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    /// <summary>
    /// Resolves only the shared safe-relative attachment namespace. Canonical dated paths use
    /// the configured site-record cloud mirror; Core preserves the legacy 附件/历史 fallback.
    /// Rooted and traversal paths deliberately fail instead of reading arbitrary local files.
    /// </summary>
    public static string ResolvePhotoPath(string stored) =>
        ResolvePhotoPath(stored, LoadAttachmentOptions());

    /// <summary>Public overload keeps the WPF seam testable without changing process configuration.</summary>
    public static string ResolvePhotoPath(string stored, SyncOptions options) =>
        AttachmentPathPresentation.Resolve(stored, options);

    private static SyncOptions LoadAttachmentOptions()
    {
        var dataDirectory = DataDirectory;
        var siteRecordDirectory = "";
        if (string.IsNullOrWhiteSpace(SyncConfigPath) || !File.Exists(SyncConfigPath))
            return new SyncOptions { DataDirectory = dataDirectory, SiteRecordDirectory = siteRecordDirectory };

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SyncConfigPath, Encoding.UTF8));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return new SyncOptions { DataDirectory = dataDirectory, SiteRecordDirectory = siteRecordDirectory };

            var configDirectory = Path.GetDirectoryName(SyncConfigPath)!;
            var resolutionRoot = string.Equals(Path.GetFileName(configDirectory), "app", StringComparison.OrdinalIgnoreCase)
                ? Directory.GetParent(configDirectory)?.FullName ?? configDirectory
                : configDirectory;
            dataDirectory = ResolveConfiguredPath(document.RootElement, "data_dir", resolutionRoot, dataDirectory);
            siteRecordDirectory = ResolveConfiguredPath(document.RootElement, "site_record_dir", resolutionRoot, "");
        }
        catch (JsonException)
        {
            // The card can still render its existing missing-image state.
        }
        catch (IOException)
        {
            // The card can still render its existing missing-image state.
        }
        catch (UnauthorizedAccessException)
        {
            // The card can still render its existing missing-image state.
        }

        return new SyncOptions { DataDirectory = dataDirectory, SiteRecordDirectory = siteRecordDirectory };
    }

    private static string ResolveConfiguredPath(
        JsonElement root,
        string property,
        string resolutionRoot,
        string fallback)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return fallback;
        var configured = value.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(configured)) return fallback;
        return Path.GetFullPath(Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(resolutionRoot, configured));
    }
}

/// <summary>时间解析与中文格式化（库内为带时区 ISO，如 2026-05-09T21:59:00+08:00）。</summary>
public static class TimeText
{
    private static readonly string[] WeekdayNames = ["日", "一", "二", "三", "四", "五", "六"];

    /// <summary>现场墙钟偏移（+08:00）：写库时间与「今天」判定一律用现场时间，与本机时区无关。</summary>
    public static readonly TimeSpan SiteOffset = TimeSpan.FromHours(8);

    /// <summary>现场时间的现在（写路径计算推迟档位等用）。</summary>
    public static DateTimeOffset SiteNow() => DateTimeOffset.UtcNow.ToOffset(SiteOffset);

    /// <summary>与 Core 写路径一致的 ISO 格式（yyyy-MM-ddTHH:mm:ss.fff+08:00）。</summary>
    public static string ToIso(DateTimeOffset dto) =>
        dto.ToOffset(SiteOffset).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>录入框时间解析（如 2026-08-09 20:00 / 2026-08-09），按现场墙钟 +08:00；空 → null，无法识别 → FormatException。</summary>
    public static DateTimeOffset? ParseInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        string[] formats =
        [
            "yyyy-MM-dd HH:mm", "yyyy-M-d H:mm", "yyyy-MM-dd H:mm", "yyyy-M-d HH:mm",
            "yyyy-MM-dd", "yyyy-M-d",
            "yyyy/MM/dd HH:mm", "yyyy/M/d H:mm", "yyyy/MM/dd", "yyyy/M/d",
        ];
        if (DateTime.TryParseExact(raw, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ||
            DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            return new DateTimeOffset(dt, SiteOffset);
        throw new FormatException($"时间格式无法识别：{raw}（示例 2026-08-09 20:00，可省略时分）");
    }

    public static DateTimeOffset? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var dto)) return dto;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var dt)) return new DateTimeOffset(dt);
        return null;
    }

    // 一律按库内书写的墙钟（+08:00 现场时间）取日/时分，不换算本机时区——
    // 否则与 Core 端 substr(created_at,1,10) 的分日口径错位（本机非 +8 时整天偏移）。
    public static DateOnly? DayOf(string? raw) => Parse(raw) is { } dto
        ? DateOnly.FromDateTime(dto.DateTime)
        : null;

    public static string HourMinute(string? raw) =>
        Parse(raw) is { } dto ? dto.DateTime.ToString("HH:mm") : "";

    public static string MonthDay(string? raw) =>
        Parse(raw) is { } dto ? $"{dto.Month}-{dto.Day}" : "";

    /// <summary>
    /// B1/R3：计划日期——按站点 +08 自然日显示（yyyy-MM-dd），不做本机时区换算；
    /// 无效/空返回空串。
    /// </summary>
    public static string PlannedDateText(string? raw) => DayOf(raw) is { } day
        ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : "";

    /// <summary>
    /// B1/R3：提醒时刻——保留 +08 时间点（HH:mm），不做本机时区换算；
    /// 无效/空返回空串。
    /// L-12 裁定：本 API 为冻结接口、等待接线（产品当前无调用方；日期/时刻拆分的列表页展示
    /// 属于可见业务规则改动，不在本批次范围，故选择在代码中标记冻结而非擅自接线）。
    /// </summary>
    public static string ReminderTimeText(string? raw) => HourMinute(raw);

    public static string Weekday(DateOnly day) => WeekdayNames[(int)day.DayOfWeek];

    /// <summary>U3 节头：今天显「今天」，否则「8月8日·周五」。</summary>
    public static string SectionHeader(DateOnly day) =>
        day == DateOnly.FromDateTime(TimeText.SiteNow().DateTime)
            ? "今天"
            : $"{day.Month}月{day.Day}日·周{Weekday(day)}";

    /// <summary>顶栏 / 当日面板标题：「8月8日 周五」。</summary>
    public static string DayTitle(DateOnly day) => $"{day.Month}月{day.Day}日 周{Weekday(day)}";
}
