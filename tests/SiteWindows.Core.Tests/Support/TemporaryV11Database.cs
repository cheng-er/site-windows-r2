using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Tests.Support;

internal sealed class TemporaryV11Database : IAsyncDisposable
{
    private readonly string _directory;

    private TemporaryV11Database(string directory)
    {
        _directory = directory;
        Path = System.IO.Path.Combine(directory, "console-v11.db");
    }

    public string Path { get; }

    public static async Task<TemporaryV11Database> CreateAsync(bool includeSample = true)
    {
        var directory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "SiteWindows.Core.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var database = new TemporaryV11Database(directory);
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=DELETE;
            CREATE TABLE items (
              id TEXT PRIMARY KEY, item_type TEXT NOT NULL, text TEXT NOT NULL DEFAULT '',
              photos TEXT NOT NULL DEFAULT '[]', created_at TEXT NOT NULL,
              created_by TEXT NOT NULL DEFAULT 'pc', site_area TEXT NOT NULL DEFAULT '',
              linked_node TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '[]',
              updated_at TEXT NOT NULL, status TEXT NOT NULL DEFAULT '',
              due_at TEXT NOT NULL DEFAULT '', due_updated_at TEXT NOT NULL DEFAULT '',
              priority TEXT NOT NULL DEFAULT '', owner TEXT NOT NULL DEFAULT '',
              assigner TEXT NOT NULL DEFAULT '', next_action TEXT NOT NULL DEFAULT '',
              needs_report INTEGER NOT NULL DEFAULT 0, result TEXT NOT NULL DEFAULT '',
              closed_at TEXT NOT NULL DEFAULT '', closed_by TEXT NOT NULL DEFAULT '',
              category TEXT NOT NULL DEFAULT '', severity TEXT NOT NULL DEFAULT '',
              rectify_photos TEXT NOT NULL DEFAULT '[]', biz_type TEXT NOT NULL DEFAULT '',
              source_kind TEXT NOT NULL DEFAULT '', planned_date TEXT NOT NULL DEFAULT '',
              archived INTEGER NOT NULL DEFAULT 0, promoted_to TEXT NOT NULL DEFAULT '',
              promoted_from TEXT NOT NULL DEFAULT '', origin_ref TEXT NOT NULL DEFAULT '',
              sync_rev INTEGER NOT NULL DEFAULT 0, pending_decision INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL);
            CREATE TABLE timeline (
              id INTEGER PRIMARY KEY AUTOINCREMENT, item_id TEXT NOT NULL,
              at TEXT NOT NULL, by_end TEXT NOT NULL, action TEXT NOT NULL,
              content TEXT NOT NULL DEFAULT '',
              FOREIGN KEY(item_id) REFERENCES items(id)
            );
            CREATE TABLE edit_log (
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL,
              source TEXT NOT NULL, tbl TEXT NOT NULL, item_id TEXT NOT NULL,
              field TEXT NOT NULL DEFAULT '', op TEXT NOT NULL DEFAULT 'update',
              old_value TEXT NOT NULL DEFAULT '', new_value TEXT NOT NULL DEFAULT '',
              result TEXT NOT NULL DEFAULT 'success'
            );
            CREATE TABLE sync_outbox (
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL,
              event TEXT NOT NULL, item_id TEXT NOT NULL,
              payload TEXT NOT NULL DEFAULT '{}', delivered INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE daily_logs (
              date TEXT PRIMARY KEY, front TEXT NOT NULL, sections TEXT NOT NULL,
              src_mtime REAL NOT NULL, imported_at TEXT NOT NULL
            );
            CREATE TABLE progress_nodes (
              id TEXT PRIMARY KEY, sequence TEXT NOT NULL DEFAULT '',
              title TEXT NOT NULL DEFAULT '', level1 TEXT NOT NULL DEFAULT '',
              unit TEXT NOT NULL DEFAULT '', workface TEXT NOT NULL DEFAULT '',
              hierarchy TEXT NOT NULL DEFAULT '', is_summary INTEGER NOT NULL DEFAULT 0,
              is_leaf INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT '',
              planned_start TEXT NOT NULL DEFAULT '', target_finish TEXT NOT NULL DEFAULT '',
              latest_progress TEXT NOT NULL DEFAULT '', actual_finish_date TEXT NOT NULL DEFAULT '',
              updated_at TEXT NOT NULL DEFAULT '', delay_reason TEXT NOT NULL DEFAULT '',
              impact_assessment TEXT NOT NULL DEFAULT '', recovery_action TEXT NOT NULL DEFAULT '',
              delay_note TEXT NOT NULL DEFAULT '', needs_report INTEGER NOT NULL DEFAULT 0,
              gantt TEXT NOT NULL DEFAULT '{}', source TEXT NOT NULL DEFAULT '{}'
            );
            INSERT INTO meta(k, v) VALUES('schema_version', '1.1');
            """;
        await command.ExecuteNonQueryAsync();

        if (includeSample)
        {
            command.CommandText = """
                INSERT INTO items(id, item_type, text, created_at, updated_at)
                VALUES('pc-v11-sample', 'task', '迁移前样本', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00')
                """;
            await command.ExecuteNonQueryAsync();
        }

        return database;
    }

    public async Task<IReadOnlyList<string>> GetColumnsAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<string>();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    public async Task<long> GetCountAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>CR-021：按主键序返回某表的主键列名。</summary>
    public async Task<IReadOnlyList<string>> GetPrimaryKeyColumnsAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await command.ExecuteReaderAsync();
        var keyColumns = new List<(string Name, int Ordinal)>();
        while (await reader.ReadAsync())
        {
            var ordinal = reader.GetInt32(5);
            if (ordinal > 0)
            {
                keyColumns.Add((reader.GetString(1), ordinal));
            }
        }

        return keyColumns.OrderBy(column => column.Ordinal).Select(column => column.Name).ToList();
    }

    public async Task<string> GetMetaAsync(string key)
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", key);
        return (string)(await command.ExecuteScalarAsync() ?? "");
    }

    public async Task ExecuteAsync(
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadWrite;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task<string> GetJournalModeAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        return (string)(await command.ExecuteScalarAsync() ?? "");
    }

    public async Task<IReadOnlyList<OutboxRow>> GetOutboxAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, event, item_id, payload, delivered FROM sync_outbox ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<OutboxRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new OutboxRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<EditLogRow>> GetEditLogsAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, source, tbl, item_id, field, op, old_value, new_value, result
            FROM edit_log
            ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<EditLogRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new EditLogRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8)));
        }

        return rows;
    }

    internal sealed record OutboxRow(long Id, string Event, string ItemId, string Payload, int Delivered);

    internal sealed record EditLogRow(
        long Id,
        string Source,
        string Table,
        string ItemId,
        string Field,
        string Operation,
        string OldValue,
        string NewValue,
        string Result);

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        return ValueTask.CompletedTask;
    }
}
