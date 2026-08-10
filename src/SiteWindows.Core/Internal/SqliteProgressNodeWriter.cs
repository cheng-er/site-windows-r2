using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteProgressNodeWriter(SqliteConnectionFactory connections) : IProgressNodeWriter
{
    private static readonly string[] Columns =
    {
        "id", "sequence", "title", "level1", "unit", "workface", "hierarchy",
        "is_summary", "is_leaf", "status", "planned_start", "target_finish",
        "latest_progress", "actual_finish_date", "updated_at", "delay_reason",
        "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source", "locked", "locked_at", "locked_by",
    };

    public Task<ProgressNode> UpdateNodeAsync(string id, ProgressNodePatch patch, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(patch);

        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var existing = await ReadNodeAsync(connection, transaction, id, token);
            if (existing is null)
            {
                throw new KeyNotFoundException($"未找到进度节点 '{id}'。");
            }

            var values = ToValues(existing);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            var changes = new List<FieldChange>();

            ApplyPatch(values, patch, fields, changes);

            if (fields.Count == 0)
            {
                throw new ArgumentException("PATCH 未包含实际变更。", nameof(patch));
            }

            var at = Now();
            values["updated_at"] = at;
            values["locked"] = 1;
            values["locked_at"] = at;
            values["locked_by"] = "pc";
            fields.Add("updated_at");
            fields.Add("locked");
            fields.Add("locked_at");
            fields.Add("locked_by");

            await UpdateNodeAsync(connection, transaction, id, values, fields, token);

            foreach (var change in changes)
            {
                await InsertEditLogAsync(
                    connection,
                    transaction,
                    at,
                    "progress_nodes",
                    id,
                    change.Field,
                    "update",
                    change.OldValue,
                    change.NewValue,
                    token);
            }

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "progress_nodes",
                id,
                "locked",
                "update",
                existing.Locked.ToString(CultureInfo.InvariantCulture),
                "1",
                token);

            return await ReadNodeAsync(connection, transaction, id, token)
                   ?? throw new InvalidOperationException("更新后读取节点失败。");
        }, ct);
    }

    public Task<ProgressNode> AddLocalNodeAsync(ProgressNodeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var id = string.IsNullOrWhiteSpace(draft.Id) ? NewId() : draft.Id;
            var at = Now();
            var values = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = id,
                ["sequence"] = draft.Sequence,
                ["title"] = draft.Title,
                ["level1"] = draft.Level1,
                ["unit"] = draft.Unit,
                ["workface"] = draft.Workface,
                ["hierarchy"] = draft.Hierarchy,
                ["is_summary"] = draft.IsSummary,
                ["is_leaf"] = draft.IsLeaf,
                ["status"] = draft.Status,
                ["planned_start"] = draft.PlannedStart,
                ["target_finish"] = draft.TargetFinish,
                ["latest_progress"] = draft.LatestProgress,
                ["actual_finish_date"] = draft.ActualFinishDate,
                ["updated_at"] = at,
                ["delay_reason"] = draft.DelayReason,
                ["impact_assessment"] = draft.ImpactAssessment,
                ["recovery_action"] = draft.RecoveryAction,
                ["delay_note"] = draft.DelayNote,
                ["needs_report"] = draft.NeedsReport,
                ["gantt"] = draft.Gantt,
                ["source"] = draft.Source,
                ["locked"] = 1,
                ["locked_at"] = at,
                ["locked_by"] = "pc",
            };

            await InsertNodeAsync(connection, transaction, values, token);

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "progress_nodes",
                id,
                "*",
                "create",
                "",
                JsonSerializer.Serialize(new { title = draft.Title, sequence = draft.Sequence }),
                token);

            return await ReadNodeAsync(connection, transaction, id, token)
                   ?? throw new InvalidOperationException("创建后读取节点失败。");
        }, ct);
    }

    public Task DeleteNodeAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var existing = await ReadNodeAsync(connection, transaction, id, token);
            if (existing is null)
            {
                throw new KeyNotFoundException($"未找到进度节点 '{id}'。");
            }

            var at = Now();
            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM progress_nodes WHERE id=$id";
            deleteCommand.Parameters.AddWithValue("$id", id);
            await deleteCommand.ExecuteNonQueryAsync(token);

            await using var tombstoneCommand = connection.CreateCommand();
            tombstoneCommand.Transaction = transaction;
            tombstoneCommand.CommandText = """
                INSERT INTO tombstones(id, tbl, deleted_at, by_device)
                VALUES($id, 'progress_nodes', $at, 'pc')
                  ON CONFLICT(id) DO UPDATE SET tbl=excluded.tbl, deleted_at=excluded.deleted_at, by_device=excluded.by_device
                """;
            tombstoneCommand.Parameters.AddWithValue("$id", id);
            tombstoneCommand.Parameters.AddWithValue("$at", at);
            await tombstoneCommand.ExecuteNonQueryAsync(token);

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "progress_nodes",
                id,
                "*",
                "delete",
                JsonSerializer.Serialize(existing),
                "",
                token);
        }, ct);
    }

    public Task<ProgressNode> SetLockedAsync(string id, bool locked, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var existing = await ReadNodeAsync(connection, transaction, id, token);
            if (existing is null)
            {
                throw new KeyNotFoundException($"未找到进度节点 '{id}'。");
            }

            if (existing.Locked == (locked ? 1 : 0))
            {
                return existing;
            }

            var at = Now();
            var values = ToValues(existing);
            values["locked"] = locked ? 1 : 0;
            values["locked_at"] = locked ? at : "";
            values["locked_by"] = locked ? "pc" : "";
            values["updated_at"] = at;

            await UpdateNodeAsync(
                connection,
                transaction,
                id,
                values,
                new[] { "locked", "locked_at", "locked_by", "updated_at" },
                token);

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "progress_nodes",
                id,
                "locked",
                "update",
                existing.Locked.ToString(CultureInfo.InvariantCulture),
                locked ? "1" : "0",
                token);

            return await ReadNodeAsync(connection, transaction, id, token)
                   ?? throw new InvalidOperationException("更新后读取节点失败。");
        }, ct);
    }

    private static async Task<ProgressNode?> ReadNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, sequence, title, level1, unit, workface, hierarchy, is_summary,
                   is_leaf, status, planned_start, target_finish, latest_progress,
                   actual_finish_date, updated_at, delay_reason, impact_assessment,
                   recovery_action, delay_note, needs_report, gantt, source,
                   locked, locked_at, locked_by
            FROM progress_nodes
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return ReadNode(reader);
    }

    private static async Task InsertNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, object> values,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO progress_nodes({string.Join(", ", Columns)}) " +
                              $"VALUES({string.Join(", ", Columns.Select(c => "$" + c))})";
        foreach (var column in Columns)
        {
            command.Parameters.AddWithValue("$" + column, values[column]);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpdateNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        IReadOnlyDictionary<string, object> values,
        IEnumerable<string> fields,
        CancellationToken ct)
    {
        var orderedFields = Columns
            .Where(column => !string.Equals(column, "id", StringComparison.Ordinal)
                             && fields.Contains(column, StringComparer.Ordinal))
            .ToArray();
        if (orderedFields.Length == 0)
        {
            throw new InvalidOperationException("未指定可写入的 progress_nodes 字段。");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE progress_nodes SET {string.Join(", ", orderedFields.Select(f => f + "=$" + f))} " +
                              "WHERE id=$id";
        foreach (var field in orderedFields)
        {
            command.Parameters.AddWithValue("$" + field, values[field]);
        }

        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new KeyNotFoundException($"未找到进度节点 '{id}'。");
        }
    }

    private static async Task InsertEditLogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string table,
        string itemId,
        string field,
        string operation,
        string oldValue,
        string newValue,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES($at, 'win', $table, $itemId, $field, $operation, $oldValue, $newValue, 'success')
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void ApplyPatch(
        IDictionary<string, object> values,
        ProgressNodePatch patch,
        ISet<string> fields,
        ICollection<FieldChange> changes)
    {
        ApplyField(values, patch.PlannedStart, "planned_start", fields, changes);
        ApplyField(values, patch.TargetFinish, "target_finish", fields, changes);
        ApplyField(values, patch.Status, "status", fields, changes);
        ApplyField(values, patch.LatestProgress, "latest_progress", fields, changes);
        ApplyField(values, patch.ActualFinishDate, "actual_finish_date", fields, changes);
        ApplyField(values, patch.DelayReason, "delay_reason", fields, changes);
        ApplyField(values, patch.ImpactAssessment, "impact_assessment", fields, changes);
        ApplyField(values, patch.RecoveryAction, "recovery_action", fields, changes);
        ApplyField(values, patch.DelayNote, "delay_note", fields, changes);

        if (patch.NeedsReport.HasValue)
        {
            var oldValue = GetInt32(values, "needs_report");
            var newValue = patch.NeedsReport.Value;
            if (oldValue != newValue)
            {
                values["needs_report"] = newValue;
                fields.Add("needs_report");
                changes.Add(new FieldChange(
                    "needs_report",
                    oldValue.ToString(CultureInfo.InvariantCulture),
                    newValue.ToString(CultureInfo.InvariantCulture)));
            }
        }
    }

    private static void ApplyField(
        IDictionary<string, object> values,
        string? newValue,
        string field,
        ISet<string> fields,
        ICollection<FieldChange> changes)
    {
        if (newValue is null)
        {
            return;
        }

        var oldValue = GetString(values, field);
        if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
        {
            return;
        }

        values[field] = newValue;
        fields.Add(field);
        changes.Add(new FieldChange(field, oldValue, newValue));
    }

    private static Dictionary<string, object> ToValues(ProgressNode node) => new(StringComparer.Ordinal)
    {
        ["id"] = node.Id,
        ["sequence"] = node.Sequence,
        ["title"] = node.Title,
        ["level1"] = node.Level1,
        ["unit"] = node.Unit,
        ["workface"] = node.Workface,
        ["hierarchy"] = node.Hierarchy,
        ["is_summary"] = node.IsSummary,
        ["is_leaf"] = node.IsLeaf,
        ["status"] = node.Status,
        ["planned_start"] = node.PlannedStart,
        ["target_finish"] = node.TargetFinish,
        ["latest_progress"] = node.LatestProgress,
        ["actual_finish_date"] = node.ActualFinishDate,
        ["updated_at"] = node.UpdatedAt,
        ["delay_reason"] = node.DelayReason,
        ["impact_assessment"] = node.ImpactAssessment,
        ["recovery_action"] = node.RecoveryAction,
        ["delay_note"] = node.DelayNote,
        ["needs_report"] = node.NeedsReport,
        ["gantt"] = node.Gantt,
        ["source"] = node.Source,
        ["locked"] = node.Locked,
        ["locked_at"] = node.LockedAt,
        ["locked_by"] = node.LockedBy,
    };

    private static ProgressNode ReadNode(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        Sequence = GetString(reader, 1),
        Title = GetString(reader, 2),
        Level1 = GetString(reader, 3),
        Unit = GetString(reader, 4),
        Workface = GetString(reader, 5),
        Hierarchy = GetString(reader, 6),
        IsSummary = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetInt64(7), CultureInfo.InvariantCulture),
        IsLeaf = reader.IsDBNull(8) ? 0 : Convert.ToInt32(reader.GetInt64(8), CultureInfo.InvariantCulture),
        Status = GetString(reader, 9),
        PlannedStart = GetString(reader, 10),
        TargetFinish = GetString(reader, 11),
        LatestProgress = GetString(reader, 12),
        ActualFinishDate = GetString(reader, 13),
        UpdatedAt = GetString(reader, 14),
        DelayReason = GetString(reader, 15),
        ImpactAssessment = GetString(reader, 16),
        RecoveryAction = GetString(reader, 17),
        DelayNote = GetString(reader, 18),
        NeedsReport = reader.IsDBNull(19) ? 0 : Convert.ToInt32(reader.GetInt64(19), CultureInfo.InvariantCulture),
        Gantt = GetString(reader, 20),
        Source = GetString(reader, 21),
        Locked = reader.IsDBNull(22) ? 0 : Convert.ToInt32(reader.GetInt64(22), CultureInfo.InvariantCulture),
        LockedAt = GetString(reader, 23),
        LockedBy = GetString(reader, 24),
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private static string GetString(IDictionary<string, object> values, string field) =>
        values[field] is null ? "" : Convert.ToString(values[field], CultureInfo.InvariantCulture) ?? "";

    private static int GetInt32(IDictionary<string, object> values, string field) =>
        Convert.ToInt32(values[field], CultureInfo.InvariantCulture);

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string NewId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var suffix = new char[5];
        for (var i = 0; i < suffix.Length; i++)
        {
            suffix[i] = alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return $"pc-pn-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{new string(suffix)}";
    }

    private async Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var result = await operation(connection, transaction, cancellationToken);
                transaction.Commit();
                return result;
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

    private async Task ExecuteWriteAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        await ExecuteWriteAsync<object?>(async (c, t, ct) =>
        {
            await operation(c, t, ct);
            return null;
        }, cancellationToken);
    }

    private sealed record FieldChange(string Field, string OldValue, string NewValue);
}
