using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>CR-032：每个传入操作的分类结局（审计 token 用）。</summary>
internal enum V2OpOutcome
{
    Applied,
    RetainedStale,
    ConflictWinner,
    ConflictLoser,
    BlockedByDelete,
}

/// <summary>CR-032：领域物化器。只使用调用方传入的同一连接/事务，不产新操作身份。</summary>
internal static class SqliteReplicationV2DomainWriter
{
    private static readonly string[] ItemFrozenFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static readonly string[] RecurrenceFrozenFields =
    {
        "enabled", "template", "rule", "lead_days", "next_due", "created_at",
    };

    private static readonly string[] ProgressNodeFrozenFields =
    {
        "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
        "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
        "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source",
    };

    private static readonly string[] DailyLogFrozenFields =
    {
        "front", "sections", "src_mtime", "imported_at",
    };

    /// <summary>
    /// 物化一个完整 batch：先解实体寄存器，再按结局应用普通字段、时间线、墓碑与闭环组。
    /// entityDeleted 由调用方按「本批 $entity 结局或当前有效实体寄存器」解析。
    /// </summary>
    public static async Task<BatchDomainResult> ApplyBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ValidatedV2Operation> batchOps,
        IReadOnlyDictionary<string, V2OpOutcome> outcomes,
        bool entityDeleted,
        string applyTime,
        CancellationToken ct)
    {
        var entityTable = batchOps[0].Table;
        var entityItemId = batchOps[0].ItemId;
        var entityOp = batchOps.FirstOrDefault(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal));
        var isTimelineBatch = string.Equals(entityTable, "timeline", StringComparison.Ordinal);

        var created = 0;
        var appliedFields = 0;
        var timelineAdded = 0;

        if (isTimelineBatch)
        {
            foreach (var op in batchOps)
            {
                if (outcomes.TryGetValue(op.OpId, out var outcome) && outcome == V2OpOutcome.Applied)
                {
                    await ApplyTimelineAppendAsync(connection, transaction, op, applyTime, ct);
                    timelineAdded++;
                }
            }

            return new BatchDomainResult(created, appliedFields, timelineAdded);
        }

        var entitySetApplied = entityOp is not null
            && string.Equals(entityOp.Kind, "set", StringComparison.Ordinal)
            && outcomes.TryGetValue(entityOp.OpId, out var entitySetOutcome)
            && entitySetOutcome is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner;

        if (entitySetApplied)
        {
            await EnsureCompleteCreationBatchAsync(connection, transaction, entityTable, entityItemId, batchOps, ct);
            var restored = await EnsureRowAsync(connection, transaction, entityTable, entityItemId, applyTime, ct);
            if (restored)
            {
                created++;
            }

            await ClearTombstoneAsync(connection, transaction, entityTable, entityItemId, ct);
        }

        var entityDeleteApplied = entityOp is not null
            && string.Equals(entityOp.Kind, "delete", StringComparison.Ordinal)
            && outcomes.TryGetValue(entityOp.OpId, out var entityDeleteOutcome)
            && entityDeleteOutcome is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner;
        if (entityDeleteApplied)
        {
            var byDevice = entityOp!.OriginDeviceId;
            await UpsertTombstoneAsync(connection, transaction, entityTable, entityItemId, entityOp.CreatedAt, byDevice, ct);
            if (string.Equals(entityTable, "items", StringComparison.Ordinal))
            {
                await ExecuteAsync(connection, transaction, "UPDATE items SET archived=1 WHERE id=$id", ct, ("$id", entityItemId));
            }
            else
            {
                var key = string.Equals(entityTable, "daily_logs", StringComparison.Ordinal) ? "date" : "id";
                await ExecuteAsync(connection, transaction, $"DELETE FROM {entityTable} WHERE {key}=$id", ct, ("$id", entityItemId));
            }
        }

        var fieldsToApply = batchOps
            .Where(op => !string.Equals(op.Field, "$entity", StringComparison.Ordinal))
            .Where(op => outcomes.TryGetValue(op.OpId, out var outcome)
                         && outcome is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
            .ToArray();

        if (fieldsToApply.Length > 0 && !entityDeleted)
        {
            appliedFields = await ApplyOrdinaryFieldsAsync(
                connection,
                transaction,
                entityTable,
                entityItemId,
                fieldsToApply,
                applyTime,
                ct);
        }

        return new BatchDomainResult(created, appliedFields, timelineAdded);
    }

    private static async Task<int> ApplyOrdinaryFieldsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        IReadOnlyList<ValidatedV2Operation> fields,
        string applyTime,
        CancellationToken ct)
    {
        if (string.Equals(table, "items", StringComparison.Ordinal))
        {
            return await ApplyItemFieldsAsync(connection, transaction, itemId, fields, applyTime, ct);
        }

        var assignments = new List<(string Field, object Value)>();
        foreach (var op in fields)
        {
            assignments.Add((op.Field, ScalarValue(op.Field, op.Value)));
        }

        if (assignments.Count == 0)
        {
            return 0;
        }

        if (string.Equals(table, "daily_logs", StringComparison.Ordinal))
        {
            await using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM daily_logs WHERE date=$id)";
            exists.Parameters.AddWithValue("$id", itemId);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                    $"daily_logs 行不存在，普通字段无法物化：{itemId}（实体必须经 $entity/set 完整批创建）。");
            }

            var parts = assignments.Select(a => $"{a.Field}=${a.Field}");
            var sql = $"UPDATE daily_logs SET {string.Join(", ", parts)} WHERE date=$id";
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", itemId);
            foreach (var (field, value) in assignments)
            {
                command.Parameters.AddWithValue("$" + field, value);
            }

            await command.ExecuteNonQueryAsync(ct);
            return assignments.Count;
        }

        var tableColumns = table switch
        {
            "recurrences" => RecurrenceFrozenFields,
            "progress_nodes" => ProgressNodeFrozenFields,
            _ => throw new InvalidOperationException($"不支持的物化表 {table}"),
        };

        var updateColumns = assignments.Select(a => a.Field)
            .Where(field => tableColumns.Contains(field, StringComparer.Ordinal))
            .ToArray();
        if (updateColumns.Length == 0)
        {
            return 0;
        }

        var extra = string.Equals(table, "progress_nodes", StringComparison.Ordinal)
            ? "updated_at=$updatedAt"
            : "";
        var setClause = string.Join(", ", updateColumns.Select(field => field + "=$" + field));
        if (extra.Length > 0)
        {
            setClause += ", " + extra;
        }

        var key = "id";
        var upsert = string.Equals(table, "recurrences", StringComparison.Ordinal) ? "recurrences" : "progress_nodes";
        await using var command2 = connection.CreateCommand();
        command2.Transaction = transaction;
        command2.CommandText = $"UPDATE {upsert} SET {setClause} WHERE {key}=$id";
        command2.Parameters.AddWithValue("$id", itemId);
        foreach (var (field, value) in assignments)
        {
            command2.Parameters.AddWithValue("$" + field, value);
        }

        if (extra.Length > 0)
        {
            command2.Parameters.AddWithValue("$updatedAt", applyTime);
        }

        if (await command2.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"{upsert} 行不存在，普通字段无法物化：{itemId}。");
        }

        return updateColumns.Length;
    }

    private static async Task<int> ApplyItemFieldsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        IReadOnlyList<ValidatedV2Operation> fields,
        string applyTime,
        CancellationToken ct)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var op in fields)
        {
            if (op.Field is "due_at" or "remind_at")
            {
                values[op.Field] = ScalarValue(op.Field, op.Value);
                var stampField = op.Field == "due_at" ? "due_updated_at" : "remind_updated_at";
                values[stampField] = op.CreatedAt;
            }
            else
            {
                values[op.Field] = ScalarValue(op.Field, op.Value);
            }
        }

        values["updated_at"] = applyTime;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sync_rev FROM items WHERE id=$id";
        command.Parameters.AddWithValue("$id", itemId);
        var current = await command.ExecuteScalarAsync(ct);
        if (current is null or DBNull)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"items 行不存在，普通字段无法物化：{itemId}（实体必须经 $entity/set 完整批创建）。");
        }

        var syncRev = Convert.ToInt64(current, CultureInfo.InvariantCulture) + 1;
        values["sync_rev"] = syncRev;

        var columns = values.Keys.ToArray();
        var setClause = string.Join(", ", columns.Select(field => field + "=$" + field));
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = $"UPDATE items SET {setClause} WHERE id=$id";
        foreach (var (field, value) in values)
        {
            update.Parameters.AddWithValue("$" + field, value);
        }

        update.Parameters.AddWithValue("$id", itemId);
        await update.ExecuteNonQueryAsync(ct);
        return fields.Count;
    }

    private static async Task<bool> EnsureRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        string applyTime,
        CancellationToken ct)
    {
        var key = string.Equals(table, "daily_logs", StringComparison.Ordinal) ? "date" : "id";
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} WHERE {key}=$id)";
        exists.Parameters.AddWithValue("$id", itemId);
        var present = Convert.ToInt64(await exists.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
        if (present)
        {
            return false;
        }

        if (string.Equals(table, "items", StringComparison.Ordinal))
        {
            // 空行只满足物理 NOT NULL 约束；真实值由同一批的字段操作写入。
            await ExecuteAsync(
                connection,
                transaction,
                """
                INSERT INTO items(id, item_type, created_at, updated_at, sync_rev, sj_last_status)
                VALUES($id, '', $at, $at, 1, '')
                """,
                ct,
                ("$id", itemId),
                ("$at", applyTime));
        }
        else
        {
            var columns = table switch
            {
                "recurrences" => RecurrenceFrozenFields,
                "progress_nodes" => ProgressNodeFrozenFields,
                "daily_logs" => DailyLogFrozenFields,
                _ => throw new InvalidOperationException($"不支持的物化表 {table}"),
            };
            var placeholder = string.Join(", ", columns.Select((_, index) => "$f" + index));
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO {table}({key}, {string.Join(", ", columns)}) VALUES($id, {placeholder})";
            command.Parameters.AddWithValue("$id", itemId);
            for (var index = 0; index < columns.Length; index++)
            {
                var field = columns[index];
                object value = field switch
                {
                    "enabled" or "lead_days" or "is_summary" or "is_leaf" or "needs_report" => 0,
                    "src_mtime" => 0d,
                    _ => "",
                };
                command.Parameters.AddWithValue("$f" + index, value);
            }

            await command.ExecuteNonQueryAsync(ct);
            if (string.Equals(table, "progress_nodes", StringComparison.Ordinal))
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    "UPDATE progress_nodes SET updated_at=$at WHERE id=$id",
                    ct,
                    ("$id", itemId),
                    ("$at", applyTime));
            }
        }

        return true;
    }

    private static async Task EnsureCompleteCreationBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        IReadOnlyList<ValidatedV2Operation> batchOps,
        CancellationToken ct)
    {
        var required = table switch
        {
            "items" => ItemFrozenFields,
            "recurrences" => RecurrenceFrozenFields,
            "progress_nodes" => ProgressNodeFrozenFields,
            "daily_logs" => DailyLogFrozenFields,
            _ => throw new InvalidOperationException($"不支持的物化表 {table}"),
        };

        var byField = batchOps
            .Where(op => !string.Equals(op.Field, "$entity", StringComparison.Ordinal))
            .ToDictionary(op => op.Field, StringComparer.Ordinal);
        var missing = required.Where(field => !byField.ContainsKey(field)).ToArray();
        if (missing.Length > 0)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"创建/恢复批缺少必填字段：{string.Join(",", missing)}");
        }

        // 恢复语义：实体已删除（墓碑在册）时，必填字段的每个操作都必须严格新于删除态；
        // 非获胜的必填字段（版本不高于删除）会被删除态拒绝，恢复必须整体回滚。
        var deleteVersion = await ReadDeleteLogicalVersionAsync(connection, transaction, table, itemId, ct);
        if (deleteVersion is null)
        {
            return;
        }

        var stale = required.Where(field => byField[field].LogicalVersion <= deleteVersion).ToArray();
        if (stale.Length > 0)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"恢复批必填字段未战胜删除态：{string.Join(",", stale)}");
        }
    }

    private static async Task<long?> ReadDeleteLogicalVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        CancellationToken ct)
    {
        await using var tombstone = connection.CreateCommand();
        tombstone.Transaction = transaction;
        tombstone.CommandText = "SELECT EXISTS(SELECT 1 FROM tombstones WHERE tbl=$t AND id=$i)";
        tombstone.Parameters.AddWithValue("$t", table);
        tombstone.Parameters.AddWithValue("$i", itemId);
        if (Convert.ToInt64(await tombstone.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
        {
            return null;
        }

        await using var version = connection.CreateCommand();
        version.Transaction = transaction;
        version.CommandText = """
            SELECT o.logical_version FROM replication_field_versions fv
            JOIN replication_ops o ON o.op_id = fv.op_id
            WHERE fv.tbl=$t AND fv.item_id=$i AND fv.field='$entity'
            """;
        version.Parameters.AddWithValue("$t", table);
        version.Parameters.AddWithValue("$i", itemId);
        var value = await version.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task ApplyTimelineAppendAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation op,
        string applyTime,
        CancellationToken ct)
    {
        await using var parent = connection.CreateCommand();
        parent.Transaction = transaction;
        parent.CommandText = "SELECT EXISTS(SELECT 1 FROM items WHERE id=$id)";
        parent.Parameters.AddWithValue("$id", op.ItemId);
        if (Convert.ToInt64(await parent.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"timeline 父事项不存在：{op.ItemId}");
        }

        var at = op.Value.TryGetProperty("at", out var atValue) ? atValue.GetString() ?? "" : "";
        var byEnd = op.Value.TryGetProperty("by_end", out var byEndValue) ? byEndValue.GetString() ?? "" : "";
        var action = op.Value.TryGetProperty("action", out var actionValue) ? actionValue.GetString() ?? "" : "";
        var content = op.Value.TryGetProperty("content", out var contentValue) ? contentValue.GetString() ?? "" : "";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO timeline(item_id, at, by_end, action, content, event_id)
            VALUES($itemId, $at, $byEnd, $action, $content, $eventId)
            """;
        command.Parameters.AddWithValue("$itemId", op.ItemId);
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$byEnd", byEnd);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$eventId", op.OpId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static object ScalarValue(string field, JsonElement value)
    {
        if (ReplicationSurface.IsJsonTextColumn("items", field)
            || ReplicationSurface.IsJsonTextColumn("recurrences", field)
            || ReplicationSurface.IsJsonTextColumn("progress_nodes", field)
            || ReplicationSurface.IsJsonTextColumn("daily_logs", field))
        {
            return value.GetRawText();
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number when value.TryGetInt64(out var integral) => integral,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.Null => "",
            _ => value.GetRawText(),
        };
    }

    private static async Task UpsertTombstoneAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        string deletedAt,
        string byDevice,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device)
            VALUES($id, $table, $deletedAt, $byDevice)
            ON CONFLICT(tbl, id) DO UPDATE SET
              deleted_at=excluded.deleted_at, by_device=excluded.by_device
            """;
        command.Parameters.AddWithValue("$id", itemId);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$deletedAt", deletedAt);
        command.Parameters.AddWithValue("$byDevice", byDevice);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ClearTombstoneAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            "DELETE FROM tombstones WHERE tbl=$table AND id=$id",
            ct,
            ("$table", table),
            ("$id", itemId));
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct);
    }
}

internal sealed record BatchDomainResult(int Created, int AppliedFields, int TimelineAdded);
