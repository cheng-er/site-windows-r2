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
        "gantt", "source", "plan_generation_id",
    };

    /// <summary>CR-031：设计 31 §5.3 的 progress_nodes 冻结复制面（不含 updated_at 与 locked*）。</summary>
    private static readonly HashSet<string> ReplicatedNodeFields = new(
        ReplicationSurface.ProgressNodeFields.Where(field =>
            !string.Equals(field, "plan_generation_id", StringComparison.Ordinal)),
        StringComparer.Ordinal);

    public Task<ProgressNode> UpdateNodeAsync(string id, ProgressNodePatch patch, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(patch);

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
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
            fields.Add("updated_at");

            await UpdateNodeAsync(connection, transaction, id, values, fields, token);

            // CR-031：只记录实际变化的冻结复制字段；updated_at 与 locked* 不产操作。
            foreach (var field in fields)
            {
                if (!ReplicatedNodeFields.Contains(field))
                {
                    continue;
                }

                collector.AddRegister(
                    "progress_nodes",
                    id,
                    field,
                    "set",
                    ReplicationSurface.ValueElement("progress_nodes", field, values[field]),
                    at);
            }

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

            return await ReadNodeAsync(connection, transaction, id, token)
                   ?? throw new InvalidOperationException("更新后读取节点失败。");
        }, ct);
    }

    public Task<ProgressNode> AddLocalNodeAsync(ProgressNodeDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var id = string.IsNullOrWhiteSpace(draft.Id) ? NewId() : draft.Id;
            var at = Now();

            // CR-034 6.2：current generation 只由 marker FV 决定；存在时物理行写当前 ID，
            // 完整 create batch 含 plan_generation_id 锚；无 marker 保持 legacy '' 且不发 generation op。
            var currentGeneration = await SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
                connection, transaction, token);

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
                ["plan_generation_id"] = currentGeneration ?? "",
            };

            await InsertNodeAsync(connection, transaction, values, token);
            RecordNodeCreate(collector, values, at, currentGeneration);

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

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadNodeAsync(connection, transaction, id, token);
            if (existing is null)
            {
                throw new KeyNotFoundException($"未找到进度节点 '{id}'。");
            }

            var at = Now();
            var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
                connection, transaction, token);
            collector.AddRegister(
                "progress_nodes",
                id,
                "$entity",
                "delete",
                JsonSerializer.SerializeToElement((object?)null),
                at);
            await using var deleteCommand = connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM progress_nodes WHERE id=$id";
            deleteCommand.Parameters.AddWithValue("$id", id);
            await deleteCommand.ExecuteNonQueryAsync(token);

            await using var tombstoneCommand = connection.CreateCommand();
            tombstoneCommand.Transaction = transaction;
            tombstoneCommand.CommandText = """
                INSERT INTO tombstones(id, tbl, deleted_at, by_device)
                VALUES($id, 'progress_nodes', $at, $deviceId)
                  ON CONFLICT(tbl, id) DO UPDATE SET deleted_at=excluded.deleted_at, by_device=excluded.by_device
                """;
            tombstoneCommand.Parameters.AddWithValue("$id", id);
            tombstoneCommand.Parameters.AddWithValue("$at", at);
            tombstoneCommand.Parameters.AddWithValue("$deviceId", deviceId);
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
        return Task.FromException<ProgressNode>(
            new NotSupportedException("CR-010-R 已移除工程节点锁；请直接新增、修改或删除节点。"));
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
                   locked, locked_at, locked_by, plan_generation_id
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
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', $table, $itemId, $field, $operation, $oldValue, $newValue, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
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
        ["plan_generation_id"] = node.PlanGenerationId,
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
        PlanGenerationId = GetString(reader, 25),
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
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var collector = new ReplicationCollector();
                _ = SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction, collector);
                var result = await operation(connection, transaction, collector, cancellationToken);
                await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, cancellationToken);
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
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        await ExecuteWriteAsync<object?>(async (c, t, collector, ct) =>
        {
            await operation(c, t, collector, ct);
            return null;
        }, cancellationToken);
    }

    /// <summary>CR-031：完整创建批——$entity/set + 冻结复制字段（不含 updated_at / locked*）。
    /// CR-034 6.2：current generation 存在时额外写 plan_generation_id 锚（值等于当前代），
    /// 构成接收端 21 字段完整性要求的完整 create batch；无 marker 保持 legacy 20 字段、零锚 op。</summary>
    private static void RecordNodeCreate(
        ReplicationCollector collector,
        IReadOnlyDictionary<string, object> values,
        string at,
        string? currentGeneration)
    {
        var id = Convert.ToString(values["id"], CultureInfo.InvariantCulture) ?? "";
        collector.AddRegister(
            "progress_nodes",
            id,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);
        if (currentGeneration is not null)
        {
            collector.AddRegister(
                "progress_nodes",
                id,
                "plan_generation_id",
                "set",
                JsonSerializer.SerializeToElement(currentGeneration),
                at);
        }

        foreach (var field in ReplicatedNodeFields)
        {
            collector.AddRegister(
                "progress_nodes",
                id,
                field,
                "set",
                ReplicationSurface.ValueElement("progress_nodes", field, values[field]),
                at);
        }
    }

    private sealed record FieldChange(string Field, string OldValue, string NewValue);
}
