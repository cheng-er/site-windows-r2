using System.Globalization;
using System.IO;

namespace SiteWindows.App.Services;

/// <summary>
/// 运行环境：数据库路径解析（--db 参数 &gt; SITE_WINDOWS_DB 环境变量 &gt; 开发机默认路径）
/// 与启动参数（--width/--height/--page，供验收截图用）。
/// </summary>
public static class AppEnvironment
{
    private const string DefaultDatabasePath = @"D:\CCSwitch\claude\site-console\data\console.db";

    public static string DatabasePath { get; }
    public static string DataDirectory { get; }
    public static int? WindowWidth { get; }
    public static int? WindowHeight { get; }
    public static string? InitialPage { get; }
    public static string? InitialSearch { get; }
    public static string? InitialDay { get; }
    public static bool OpenFirstCard { get; }

    static AppEnvironment()
    {
        var args = Environment.GetCommandLineArgs();
        string? db = null;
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
            }
        }

        db ??= Environment.GetEnvironmentVariable("SITE_WINDOWS_DB");
        if (string.IsNullOrWhiteSpace(db)) db = DefaultDatabasePath;
        DatabasePath = Path.GetFullPath(db);
        DataDirectory = Path.GetDirectoryName(DatabasePath)!;
    }

    /// <summary>照片相对路径（如 附件/历史/wx_x.jpg）→ 绝对路径；已 rooted 则原样返回。</summary>
    public static string ResolvePhotoPath(string stored)
    {
        if (Path.IsPathRooted(stored)) return stored;
        return Path.GetFullPath(Path.Combine(DataDirectory, stored.Replace('/', Path.DirectorySeparatorChar)));
    }
}

/// <summary>时间解析与中文格式化（库内为带时区 ISO，如 2026-05-09T21:59:00+08:00）。</summary>
public static class TimeText
{
    private static readonly string[] WeekdayNames = ["日", "一", "二", "三", "四", "五", "六"];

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

    public static string Weekday(DateOnly day) => WeekdayNames[(int)day.DayOfWeek];

    /// <summary>U3 节头：今天显「今天」，否则「8月8日·周五」。</summary>
    public static string SectionHeader(DateOnly day) =>
        day == DateOnly.FromDateTime(DateTime.Today)
            ? "今天"
            : $"{day.Month}月{day.Day}日·周{Weekday(day)}";

    /// <summary>顶栏 / 当日面板标题：「8月8日 周五」。</summary>
    public static string DayTitle(DateOnly day) => $"{day.Month}月{day.Day}日 周{Weekday(day)}";
}
