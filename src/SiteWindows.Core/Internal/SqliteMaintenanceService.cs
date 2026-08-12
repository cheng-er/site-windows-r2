using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private const string ChainSeedKey = "backup_chain_seed";
    private static readonly TimeSpan ChinaOffset = SiteClock.ChinaOffset;
    private static readonly Regex BackupFileName = new(
        "^win-console-\\d{4}-\\d{2}-\\d{2}\\.db$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly SqliteConnectionFactory _connections;
    private readonly string _databasePath;
    private readonly string _rootBackupDirectory;
    private string? _chainDirectory;

    public SqliteMaintenanceService(SqliteConnectionFactory connections, string databasePath)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _connections = connections;
        _databasePath = Path.GetFullPath(databasePath);
        _rootBackupDirectory = Path.Combine(Path.GetDirectoryName(_databasePath)!, "备份");
    }

    /// <summary>
    /// CR-024A：备份链目录 = 备份\{chainId}\，chainId = SHA256(规范化库路径 + 库内种子) 前 16 位。
    /// 同一目录下的生产库/预演库/底档因此各有自己的命名空间，不再互相覆盖。
    /// </summary>
    private async Task<string> ResolveChainDirectoryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (_chainDirectory is not null) return _chainDirectory;

        var seed = await ReadOrCreateChainSeedAsync(connection, transaction, cancellationToken);
        // 路径必须规范化并折叠大小写：否则 D:\a\x.db 与 d:/a/x.db 会算成两条链。
        var normalizedPath = _databasePath.ToLowerInvariant();
        // 沿用仓内既有写法（见 SqliteSyncService.cs:1969），不要换成 ToHexStringLower。
        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath + seed))).ToLowerInvariant();
        _chainDirectory = Path.Combine(_rootBackupDirectory, digest[..16]);
        return _chainDirectory;
    }

    /// <summary>
    /// 种子一次生成、永不改写。存 meta 行而非 schema——设计方已实测旧版 Python 的
    /// db.initialize() 只 upsert schema_version、从不删 meta 行，种子可安全共存。
    /// </summary>
    private static async Task<string> ReadOrCreateChainSeedAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT v FROM meta WHERE k=$key";
            read.Parameters.AddWithValue("$key", ChainSeedKey);
            var existing = Convert.ToString(await read.ExecuteScalarAsync(cancellationToken));
            if (!string.IsNullOrWhiteSpace(existing)) return existing;
        }

        var seed = IdGen.New();
        await using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            INSERT INTO meta(k, v) VALUES($key, $value)
            ON CONFLICT(k) DO UPDATE SET v=excluded.v
            """;
        write.Parameters.AddWithValue("$key", ChainSeedKey);
        write.Parameters.AddWithValue("$value", seed);
        await write.ExecuteNonQueryAsync(cancellationToken);
        return seed;
    }

    public async Task<BackupResult> BackupAsync(CancellationToken cancellationToken = default)
    {
        var backupAt = DateTimeOffset.UtcNow.ToOffset(ChinaOffset);
        var backupRunId = IdGen.New();

        // O8：写门只覆盖「必须碰到源库」的部分 —— 解链目录 + 生成已验证快照。
        // SHA-256 摘要针对不可变临时文件，在门外计算；审计插入再次短暂取门。
        string chainDirectory;
        string target;
        string temporary;
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var source = await _connections.OpenForWriteAsync(cancellationToken);

            // CR-024A：链目录要先解出来（可能需要写入种子），再算目标路径。
            chainDirectory = await ResolveChainDirectoryAsync(source, null, cancellationToken);
            target = Path.Combine(chainDirectory, $"win-console-{backupAt:yyyy-MM-dd}.db");
            temporary = Path.Combine(
                chainDirectory,
                $".{Path.GetFileName(target)}.{IdGen.New()}.tmp");
            Directory.CreateDirectory(chainDirectory);

            await CreateVerifiedSnapshotAsync(source, temporary, cancellationToken);
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }

        try
        {
            // CR-024B：先算快照摘要，把 manifest 原子写到 File.Move 之前——「预写意图」。
            // 任何落地的备份文件必有 manifest 在先，启动补记才能只认 manifest、幂等。
            var (sha256, size) = await ComputeSnapshotDigestAsync(temporary, cancellationToken);
            var manifestPath = await WriteManifestAsync(
                chainDirectory,
                backupRunId,
                Path.GetFileName(target),
                sha256,
                size,
                backupAt,
                cancellationToken);

            File.Move(temporary, target, overwrite: true);

            var prunedCount = PruneOldBackups(chainDirectory);
            var backupCount = GetBackupFiles(chainDirectory).Count;

            await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
            try
            {
                await using var source = await _connections.OpenForWriteAsync(cancellationToken);
                using var transaction = source.BeginTransaction(deferred: false);
                try
                {
                    await InsertBackupAuditAsync(
                        source,
                        transaction,
                        backupAt,
                        target,
                        Path.GetFileName(chainDirectory),
                        backupCount,
                        prunedCount,
                        cancellationToken,
                        backupRunId);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
            finally
            {
                SqliteWriteGate.Instance.Release();
            }

            // 审计已提交：删掉「待审计」标记。尽力而为——删不掉也无害，
            // 下次启动补记会看到 run 已入账、直接清理（幂等）。
            DeleteManifest(manifestPath);

            return new BackupResult(target, backupAt, backupCount, prunedCount);
        }
        finally
        {
            DeleteTemporarySnapshot(temporary);
        }
    }

    public async Task<BackupStatus> LastBackupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // CR-024A：链目录要靠库内种子解出来。这里只读，不取写门。
        await using var connection = await _connections.OpenReadOnlyAsync(cancellationToken);

        // 无种子 = 从未备份过。只读连接写不了种子，直接按「没有备份」返回、绝不落盘。
        await using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT v FROM meta WHERE k=$key";
        probe.Parameters.AddWithValue("$key", ChainSeedKey);
        var seed = Convert.ToString(await probe.ExecuteScalarAsync(cancellationToken));
        if (string.IsNullOrWhiteSpace(seed))
        {
            return new BackupStatus(null, 0);
        }

        var chainDirectory = await ResolveChainDirectoryAsync(connection, null, cancellationToken);
        var backups = GetBackupFiles(chainDirectory);
        var latest = backups
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        DateTimeOffset? lastBackupAt = latest is null
            ? null
            : new DateTimeOffset(latest.LastWriteTimeUtc, TimeSpan.Zero).ToOffset(ChinaOffset);
        return new BackupStatus(lastBackupAt, backups.Count);
    }

    public async Task<BackupReconciliationResult> ReconcileBackupsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _connections.OpenForWriteAsync(cancellationToken);

            // 无种子 = 从未备份过，没有链目录可对账。只读探针，绝不创建种子。
            await using (var probe = connection.CreateCommand())
            {
                probe.CommandText = "SELECT v FROM meta WHERE k=$key";
                probe.Parameters.AddWithValue("$key", ChainSeedKey);
                var seed = Convert.ToString(await probe.ExecuteScalarAsync(cancellationToken));
                if (string.IsNullOrWhiteSpace(seed))
                {
                    return new BackupReconciliationResult(0, 0);
                }
            }

            var chainDirectory = await ResolveChainDirectoryAsync(connection, null, cancellationToken);
            if (!Directory.Exists(chainDirectory))
            {
                return new BackupReconciliationResult(0, 0);
            }

            var manifests = Directory.EnumerateFiles(chainDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(path =>
                {
                    var name = Path.GetFileName(path);
                    return name.StartsWith('.') && name.EndsWith(".manifest.json", StringComparison.Ordinal);
                })
                .ToArray();
            if (manifests.Length == 0)
            {
                return new BackupReconciliationResult(0, 0);
            }

            var audited = await ReadAuditedRunIdsAsync(connection, cancellationToken);
            var backfilled = 0;
            var cleaned = 0;
            foreach (var manifestPath in manifests)
            {
                var manifest = TryReadManifest(manifestPath);
                if (manifest is null)
                {
                    DeleteManifest(manifestPath);
                    cleaned++;
                    continue;
                }

                var fileExists = File.Exists(Path.Combine(chainDirectory, manifest.Path));
                if (audited.Contains(manifest.BackupRunId) || !fileExists)
                {
                    // 已入账（提交与删 manifest 之间崩溃），或文件从未落地（写 manifest 与 Move 之间崩溃）。
                    DeleteManifest(manifestPath);
                    cleaned++;
                    continue;
                }

                // 孤儿：文件已落地、审计缺失 → 补记一条 reconciled 审计行。
                var backupCount = GetBackupFiles(chainDirectory).Count;
                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    try
                    {
                        await InsertBackupAuditAsync(
                            connection,
                            transaction,
                            ParseTimestamp(manifest.BackupAt),
                            Path.Combine(chainDirectory, manifest.Path),
                            manifest.Chain,
                            backupCount,
                            0,
                            cancellationToken,
                            manifest.BackupRunId,
                            reconciled: true);
                        transaction.Commit();
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }

                audited.Add(manifest.BackupRunId);
                DeleteManifest(manifestPath);
                backfilled++;
            }

            return new BackupReconciliationResult(backfilled, cleaned);
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    private static async Task<HashSet<string>> ReadAuditedRunIdsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT new_value FROM edit_log WHERE source='win' AND tbl='meta' " +
            "AND item_id='daily_backup' AND op='backup'";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (await reader.IsDBNullAsync(0, cancellationToken))
            {
                continue;
            }

            var json = reader.GetString(0);
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("run", out var run)
                    && run.ValueKind == JsonValueKind.String)
                {
                    var value = run.GetString();
                    if (!string.IsNullOrEmpty(value))
                    {
                        ids.Add(value);
                    }
                }
            }
            catch (JsonException)
            {
                // 旧行不含 run，忽略。
            }
        }

        return ids;
    }

    private static BackupManifest? TryReadManifest(string manifestPath)
    {
        try
        {
            var json = File.ReadAllText(manifestPath);
            var manifest = JsonSerializer.Deserialize<BackupManifest>(json);
            if (manifest is null
                || string.IsNullOrWhiteSpace(manifest.BackupRunId)
                || string.IsNullOrWhiteSpace(manifest.Path))
            {
                return null;
            }

            return manifest;
        }
        catch (Exception exception)
            when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow.ToOffset(ChinaOffset);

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

    private static async Task<(string Sha256, long Size)> ComputeSnapshotDigestAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return (Convert.ToHexString(hash).ToLowerInvariant(), stream.Length);
    }

    private static async Task<string> WriteManifestAsync(
        string chainDirectory,
        string backupRunId,
        string fileName,
        string sha256,
        long size,
        DateTimeOffset backupAt,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(chainDirectory, $".{backupRunId}.manifest.json");
        var temporary = manifestPath + ".tmp";
        var manifest = new BackupManifest(
            backupRunId,
            Path.GetFileName(chainDirectory),
            fileName,
            sha256,
            size,
            FormatTimestamp(backupAt));
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(manifest), cancellationToken);
        File.Move(temporary, manifestPath, overwrite: true);
        return manifestPath;
    }

    private static void DeleteManifest(string manifestPath)
    {
        try
        {
            if (File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 删不掉无害：下次启动补记会因 run 已入账而清理。
        }
    }

    private static int PruneOldBackups(string chainDirectory)
    {
        var obsolete = GetBackupFiles(chainDirectory)
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(RetentionCount)
            .ToArray();
        foreach (var backup in obsolete)
        {
            backup.Delete();
        }

        return obsolete.Length;
    }

    /// <summary>
    /// CR-024A：只在本链目录内枚举。根 `备份\` 下的历史文件（旧命名 console-*.db、
    /// 以及 -shm/-wal 残留）**一律不碰**——那是用户仅有的真实备份，既不计数也不清理。
    /// </summary>
    private static List<FileInfo> GetBackupFiles(string chainDirectory)
    {
        if (!Directory.Exists(chainDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(chainDirectory, "*.db", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .Where(file => BackupFileName.IsMatch(file.Name))
            .ToList();
    }

    private static async Task InsertBackupAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset backupAt,
        string path,
        string chainId,
        int backupCount,
        int prunedCount,
        CancellationToken cancellationToken,
        string backupRunId,
        bool reconciled = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', 'meta', 'daily_backup', 'snapshot', 'backup', '', $newValue, $result, $batchId)
            """;
        command.Parameters.AddWithValue("$at", FormatTimestamp(backupAt));
        command.Parameters.AddWithValue(
            "$newValue",
            JsonSerializer.Serialize(new
            {
                run = backupRunId,
                chain = chainId,
                path = Path.GetFileName(path),
                count = backupCount,
                pruned = prunedCount,
                reconciled,
            }));
        command.Parameters.AddWithValue("$result", reconciled ? "reconciled" : "success");
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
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

/// <summary>
/// CR-024B：备份的「待审计」标记。写在 File.Move 之前（预写意图），审计提交后删除。
/// Sha256/Size 本 CR 不读——留给 CR-025 恢复时校验（设计\15 §7.2），勿删。
/// </summary>
internal sealed record BackupManifest(
    string BackupRunId,
    string Chain,
    string Path,
    string Sha256,
    long Size,
    string BackupAt);
