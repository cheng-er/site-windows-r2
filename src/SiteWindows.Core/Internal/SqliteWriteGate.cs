namespace SiteWindows.Core.Internal;

/// <summary>
/// One process-wide gate for every Core SQLite write path. SQLite IMMEDIATE transactions and the
/// busy timeout protect cross-process access; this gate keeps the app's writer and sync paths
/// mutually exclusive without blocking WAL readers.
/// </summary>
internal static class SqliteWriteGate
{
    public static SemaphoreSlim Instance { get; } = new(1, 1);
}
