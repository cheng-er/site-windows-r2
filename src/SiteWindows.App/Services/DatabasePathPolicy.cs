using System.IO;

namespace SiteWindows.App.Services;

/// <summary>
/// A4-1: default database path and refuse-to-create-empty-db guard.
/// </summary>
public static class DatabasePathPolicy
{
    public const string DefaultDatabasePath = @"D:\CCSwitch\claude\site-windows\data\console.db";
    public const string LegacyDatabasePath = @"D:\CCSwitch\claude\site-console\data\console.db";

    public static string? DescribeMissingDatabase(
        string resolvedPath,
        bool usedDefaultPath,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var resolved = Path.GetFullPath(resolvedPath);
        if (fileExists(resolved))
        {
            return null;
        }

        var legacy = Path.GetFullPath(LegacyDatabasePath);
        if (usedDefaultPath && fileExists(legacy))
        {
            return "检测到旧库仍在 "
                + legacy
                + "，默认新路径尚无库文件。请先完成迁库，或使用 --db 指定库路径。禁止在此静默新建空库。";
        }

        return $"未找到数据库：{resolved}（可用 --db 或 SITE_WINDOWS_DB 指定）";
    }
}
