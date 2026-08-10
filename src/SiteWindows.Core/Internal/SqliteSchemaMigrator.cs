using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteConnectionFactory
{
    private readonly string _databasePath;

    public SqliteConnectionFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
    }

    public async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());

        await connection.OpenAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout=5000", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA query_only=ON", cancellationToken);
        return connection;
    }

    public async Task<SqliteConnection> OpenForMigrationAsync(CancellationToken cancellationToken)
    {
        return await OpenForWriteAsync(cancellationToken);
    }

    public async Task<SqliteConnection> OpenForWriteAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());

        await connection.OpenAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout=5000", cancellationToken);
        var journalMode = await ExecuteScalarAsync(connection, "PRAGMA journal_mode=WAL", cancellationToken);
        if (!string.Equals(journalMode?.ToString(), "wal", StringComparison.OrdinalIgnoreCase))
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException("SQLite database could not be switched to WAL mode.");
        }

        await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=NORMAL", cancellationToken);
        return connection;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ExecuteScalarAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}

internal sealed class SqliteSchemaMigrator(SqliteConnectionFactory connections) : ISchemaMigrator
{
    private const string TargetSchemaVersion = "1.4";

    public async Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForMigrationAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var currentVersion = await GetSchemaVersionAsync(connection, transaction, cancellationToken);
                if (currentVersion is not "1.1" and not "1.2" and not "1.3" and not TargetSchemaVersion)
                {
                    throw new InvalidOperationException(
                        $"Unsupported schema version '{currentVersion}'. Expected 1.1, 1.2, 1.3, or {TargetSchemaVersion}.");
                }

                var columns = await GetItemColumnsAsync(connection, transaction, cancellationToken);
                if (columns.Count == 0)
                {
                    throw new InvalidOperationException("The items table is required before the v1.4 migration.");
                }

                var remindAtAdded = false;
                if (!columns.Contains("remind_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN remind_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    remindAtAdded = true;
                }

                var remindUpdatedAtAdded = false;
                if (!columns.Contains("remind_updated_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN remind_updated_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    remindUpdatedAtAdded = true;
                }

                var sjLastStatusAdded = false;
                if (!columns.Contains("sj_last_status"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN sj_last_status TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    sjLastStatusAdded = true;
                }

                var recurrencesTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "recurrences",
                    cancellationToken);
                if (recurrencesTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE recurrences (
                      id TEXT PRIMARY KEY,
                      enabled INTEGER NOT NULL DEFAULT 1,
                      template TEXT NOT NULL,
                      rule TEXT NOT NULL,
                      lead_days INTEGER NOT NULL DEFAULT 0,
                      next_due TEXT NOT NULL,
                      created_at TEXT NOT NULL
                    )
                    """,
                    cancellationToken);
                }

                var nextStepsAdded = false;
                if (!columns.Contains("next_steps"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN next_steps TEXT NOT NULL DEFAULT '[]'",
                        cancellationToken);
                    nextStepsAdded = true;
                }

                var reminderFiredTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "reminder_fired",
                    cancellationToken);
                if (reminderFiredTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE reminder_fired (
                      id INTEGER PRIMARY KEY AUTOINCREMENT,
                      item_id TEXT NOT NULL,
                      kind TEXT NOT NULL,
                      at TEXT NOT NULL,
                      fired_at TEXT NOT NULL,
                      UNIQUE(item_id, kind, at)
                    )
                    """,
                        cancellationToken);
                }

                var tombstonesTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "tombstones",
                    cancellationToken);
                if (tombstonesTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE IF NOT EXISTS tombstones (
                      id TEXT PRIMARY KEY,
                      tbl TEXT NOT NULL,
                      deleted_at TEXT NOT NULL,
                      by_device TEXT NOT NULL DEFAULT ''
                    )
                    """,
                        cancellationToken);
                }

                var progressNodeColumns = await GetProgressNodeColumnsAsync(connection, transaction, cancellationToken);
                var progressNodesLockedAdded = false;
                if (!progressNodeColumns.Contains("locked"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked INTEGER NOT NULL DEFAULT 0",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                if (!progressNodeColumns.Contains("locked_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                if (!progressNodeColumns.Contains("locked_by"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked_by TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                var schemaVersionUpdated = !string.Equals(
                    currentVersion,
                    TargetSchemaVersion,
                    StringComparison.Ordinal);
                if (schemaVersionUpdated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "UPDATE meta SET v=$version WHERE k='schema_version'",
                        cancellationToken,
                        ("$version", TargetSchemaVersion));
                }

                transaction.Commit();

                var appliedChangeCount = Convert.ToInt32(remindAtAdded)
                    + Convert.ToInt32(remindUpdatedAtAdded)
                    + Convert.ToInt32(sjLastStatusAdded)
                    + Convert.ToInt32(recurrencesTableCreated)
                    + Convert.ToInt32(nextStepsAdded)
                    + Convert.ToInt32(reminderFiredTableCreated)
                    + Convert.ToInt32(tombstonesTableCreated)
                    + Convert.ToInt32(progressNodesLockedAdded);
                return new MigrationResult(
                    TargetSchemaVersion,
                    appliedChangeCount,
                    remindAtAdded,
                    remindUpdatedAtAdded,
                    recurrencesTableCreated,
                    schemaVersionUpdated,
                    nextStepsAdded,
                    reminderFiredTableCreated,
                    tombstonesTableCreated,
                    progressNodesLockedAdded);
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
    }

    private static async Task<string> GetSchemaVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k='schema_version'";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            throw new InvalidOperationException("meta.schema_version is required before the v1.4 migration.");
        }

        return Convert.ToString(value) ?? "";
    }

    private static async Task<HashSet<string>> GetItemColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(items)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<HashSet<string>> GetProgressNodeColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(progress_nodes)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
        command.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
