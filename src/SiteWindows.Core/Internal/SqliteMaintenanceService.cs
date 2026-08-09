using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Creates WAL-safe local database snapshots through SQLite's backup API. A temporary snapshot is
/// checked before atomically replacing the daily file, so an interrupted backup never damages the
/// last usable one.
/// </summary>
internal sealed class SqliteMaintenanceService : IMaintenanceService
{
    private const int RetentionCount = 14;
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private static readonly Regex BackupFileName = new(
        "^win-console-\\d{4}-\\d{2}-\\d{2}\\.db$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly SqliteConnectionFactory _connections;
    private readonly string _backupDirectory;

    public SqliteMaintenanceService(SqliteConnectionFactory connections, string databasePath)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _connections = connections;
        _backupDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "备份");
    }

    public async Task<BackupResult> BackupAsync(CancellationToken cancellationToken = default)
    {
        var backupAt = DateTimeOffset.UtcNow.ToOffset(ChinaOffset);
        var target = Path.Combine(
            _backupDirectory,
            $"win-console-{backupAt:yyyy-MM-dd}.db");
        var temporary = Path.Combine(
            _backupDirectory,
            $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_backupDirectory);
            await using var source = await _connections.OpenForWriteAsync(cancellationToken);
            try
            {
                await CreateVerifiedSnapshotAsync(source, temporary, cancellationToken);
                File.Move(temporary, target, overwrite: true);

                var prunedCount = PruneOldBackups();
                var backupCount = GetBackupFiles().Count;
                using var transaction = source.BeginTransaction(deferred: false);
                try
                {
                    await InsertBackupAuditAsync(
                        source,
                        transaction,
                        backupAt,
                        target,
                        backupCount,
                        prunedCount,
                        cancellationToken);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }

                return new BackupResult(target, backupAt, backupCount, prunedCount);
            }
            finally
            {
                DeleteTemporarySnapshot(temporary);
            }
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    public Task<BackupStatus> LastBackupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backups = GetBackupFiles();
        var latest = backups
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        DateTimeOffset? lastBackupAt = latest is null
            ? null
            : new DateTimeOffset(latest.LastWriteTimeUtc, TimeSpan.Zero).ToOffset(ChinaOffset);
        return Task.FromResult(new BackupStatus(lastBackupAt, backups.Count));
    }

    private static async Task CreateVerifiedSnapshotAsync(
        SqliteConnection source,
        string temporary,
        CancellationToken cancellationToken)
    {
        DeleteTemporarySnapshot(temporary);
        await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = temporary,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString());
        await destination.OpenAsync(cancellationToken);

        source.BackupDatabase(destination);

        await using var integrity = destination.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        var result = Convert.ToString(await integrity.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"SQLite backup integrity check failed: {result ?? "(no result)"}.");
        }
    }

    private int PruneOldBackups()
    {
        var obsolete = GetBackupFiles()
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(RetentionCount)
            .ToArray();
        foreach (var backup in obsolete)
        {
            backup.Delete();
        }

        return obsolete.Length;
    }

    private List<FileInfo> GetBackupFiles()
    {
        if (!Directory.Exists(_backupDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(_backupDirectory, "*.db", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .Where(file => BackupFileName.IsMatch(file.Name))
            .ToList();
    }

    private static async Task InsertBackupAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset backupAt,
        string path,
        int backupCount,
        int prunedCount,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES($at, 'win', 'meta', 'daily_backup', 'snapshot', 'backup', '', $newValue, 'success')
            """;
        command.Parameters.AddWithValue("$at", FormatTimestamp(backupAt));
        command.Parameters.AddWithValue(
            "$newValue",
            $"{{\"path\":\"{Path.GetFileName(path)}\",\"count\":{backupCount},\"pruned\":{prunedCount}}}");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void DeleteTemporarySnapshot(string temporary)
    {
        if (File.Exists(temporary))
        {
            File.Delete(temporary);
        }
    }

    private static string FormatTimestamp(DateTimeOffset value) => value.ToString(
        "yyyy-MM-ddTHH:mm:ss.fffzzz",
        CultureInfo.InvariantCulture);
}
