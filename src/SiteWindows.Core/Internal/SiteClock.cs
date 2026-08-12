using System.Globalization;

namespace SiteWindows.Core.Internal;

/// <summary>Nit 4：现场时钟唯一来源 —— +08 偏移与写库时间戳格式只在此定义。</summary>
internal static class SiteClock
{
    public static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    /// <summary>写库时间戳（yyyy-MM-ddTHH:mm:ss.fff+08:00），与 Core 各写路径共用。</summary>
    public static string Now() => DateTimeOffset.UtcNow
        .ToOffset(ChinaOffset)
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    public static DateTimeOffset SiteNow() => DateTimeOffset.UtcNow.ToOffset(ChinaOffset);
}

/// <summary>Nit 4：32 位小写 hex 标识唯一来源（op/batch/generation/backup run 共用）。</summary>
internal static class IdGen
{
    public static string New() => Guid.NewGuid().ToString("N");
}
