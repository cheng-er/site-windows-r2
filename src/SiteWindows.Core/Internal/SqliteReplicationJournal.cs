using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// CR-031：一条待落盘的 shadow 复制操作。op_id 在加入 collector 时预分配，
/// timeline append 因此能在业务行插入前拿到同一 ID 写入 event_id。
/// </summary>
internal sealed record ReplicationMutation(
    string OperationId,
    string Table,
    string ItemId,
    string Field,
    string Kind,
    JsonElement Value,
    string CreatedAt);

/// <summary>CR-031：一个领域事务的本地操作收集器。显式传给事务局部 helper，最外层提交前 flush 一次。</summary>
internal sealed class ReplicationCollector
{
    private readonly List<ReplicationMutation> _mutations = [];
    private readonly Dictionary<(string Table, string ItemId, string Field), int> _registerIndex =
        new();

    public bool HasMutations => _mutations.Count > 0;

    public IReadOnlyList<ReplicationMutation> Mutations => _mutations;

    /// <summary>记录 set/delete。同一 (tbl,item_id,field) 在同一事务内合并为最终语义值。</summary>
    public void AddRegister(
        string table,
        string itemId,
        string field,
        string kind,
        JsonElement value,
        string createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (kind is not "set" and not "delete")
        {
            throw new ArgumentException($"register 操作只允许 set/delete：{kind}", nameof(kind));
        }

        ReplicationSurface.ValidateField(table, field);

        var key = (table, itemId, field);
        if (_registerIndex.TryGetValue(key, out var index))
        {
            var existing = _mutations[index];
            _mutations[index] = existing with { Kind = kind, Value = value };
            return;
        }

        _registerIndex.Add(key, _mutations.Count);
        _mutations.Add(new ReplicationMutation(
            Guid.NewGuid().ToString("N"),
            table,
            itemId,
            field,
            kind,
            value,
            createdAt));
    }

    /// <summary>记录 timeline append；返回预分配的 op_id，业务行用它写 event_id。永不合并。</summary>
    public string AddTimelineAppend(
        string itemId,
        string at,
        string byEnd,
        string action,
        string content,
        string createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var opId = Guid.NewGuid().ToString("N");
        var value = JsonSerializer.SerializeToElement(new
        {
            event_id = opId,
            at,
            by_end = byEnd,
            action,
            content,
        });
        _mutations.Add(new ReplicationMutation(
            opId,
            "timeline",
            itemId,
            "$event",
            "append",
            value,
            createdAt));
        return opId;
    }
}

/// <summary>CR-031：落盘后返回给调用方的记录摘要（design 33 推荐形状）。</summary>
internal sealed record RecordedReplicationOperation(
    long RelaySeq,
    string OperationId,
    string BatchId,
    long LogicalVersion,
    string Field);

/// <summary>
/// CR-031：shadow 复制操作的落盘端。只在本事务内写 replication_ops 与
/// replication_field_versions；不开新连接、不取写门、不 commit、不吞异常。
/// </summary>
internal static class SqliteReplicationJournal
{
    private const string RegisterFieldsSql = """
        SELECT tbl, item_id, field, logical_version, origin_device_id, op_id
        FROM replication_field_versions
        WHERE (tbl, item_id, field) IN ({0})
        """;

    public static async Task FlushAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        CancellationToken cancellationToken)
    {
        if (collector is null || !collector.HasMutations)
        {
            return;
        }

        var mutations = collector.Mutations
            .OrderBy(mutation => mutation.Table, StringComparer.Ordinal)
            .ThenBy(mutation => mutation.ItemId, StringComparer.Ordinal)
            .ThenBy(mutation => mutation.Field, StringComparer.Ordinal)
            .ThenBy(mutation => mutation.Kind, StringComparer.Ordinal)
            .ToArray();

        var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
            connection, transaction, cancellationToken);

        var batchId = Guid.NewGuid().ToString("N");
        var logicalVersion = await NextLogicalVersionAsync(connection, transaction, cancellationToken);
        var currentRegisters = await ReadCurrentRegistersAsync(
            connection, transaction, mutations, cancellationToken);

        var originSequences = new Dictionary<string, long>(StringComparer.Ordinal);
        var relaySequences = new List<RecordedReplicationOperation>(mutations.Length);
        foreach (var mutation in mutations)
        {
            if (!originSequences.TryGetValue(deviceId, out var nextOriginSeq))
            {
                nextOriginSeq = await NextOriginSeqAsync(connection, transaction, deviceId, cancellationToken);
            }

            if (nextOriginSeq >= long.MaxValue)
            {
                throw new InvalidOperationException("origin_seq 耗尽，复制写入停止。");
            }

            originSequences[deviceId] = nextOriginSeq + 1;

            // 寄存器操作：最终值等于事务前有效值时是 no-op，不落盘。
            var isRegister = mutation.Kind is "set" or "delete";
            if (isRegister)
            {
                var key = (mutation.Table, mutation.ItemId, mutation.Field);
                if (currentRegisters.TryGetValue(key, out var current)
                    && current.ValueEquals(mutation.Value))
                {
                    continue;
                }
            }

            var baseOpId = isRegister && currentRegisters.TryGetValue(
                (mutation.Table, mutation.ItemId, mutation.Field), out var baseRegister)
                ? baseRegister.OpId
                : "";

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO replication_ops(
                  op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field,
                  kind, value_json, logical_version, base_op_id, created_at)
                VALUES($opId, $originDeviceId, $originSeq, $batchId, $table, $itemId, $field,
                  $kind, $valueJson, $logicalVersion, $baseOpId, $createdAt)
                """;
            insert.Parameters.AddWithValue("$opId", mutation.OperationId);
            insert.Parameters.AddWithValue("$originDeviceId", deviceId);
            insert.Parameters.AddWithValue("$originSeq", nextOriginSeq);
            insert.Parameters.AddWithValue("$batchId", batchId);
            insert.Parameters.AddWithValue("$table", mutation.Table);
            insert.Parameters.AddWithValue("$itemId", mutation.ItemId);
            insert.Parameters.AddWithValue("$field", mutation.Field);
            insert.Parameters.AddWithValue("$kind", mutation.Kind);
            insert.Parameters.AddWithValue("$valueJson", mutation.Value.GetRawText());
            insert.Parameters.AddWithValue("$logicalVersion", logicalVersion);
            insert.Parameters.AddWithValue("$baseOpId", baseOpId);
            insert.Parameters.AddWithValue("$createdAt", mutation.CreatedAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);

            if (isRegister)
            {
                await UpsertFieldVersionAsync(
                    connection,
                    transaction,
                    mutation.Table,
                    mutation.ItemId,
                    mutation.Field,
                    logicalVersion,
                    deviceId,
                    mutation.OperationId,
                    cancellationToken);
            }

            relaySequences.Add(new RecordedReplicationOperation(
                await LastInsertRowIdAsync(connection, transaction, cancellationToken),
                mutation.OperationId,
                batchId,
                logicalVersion,
                mutation.Field));
        }
    }

    private static async Task<long> NextLogicalVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(logical_version), 0) + 1 FROM replication_ops";
        var next = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (next <= 0)
        {
            throw new InvalidOperationException("logical_version 必须大于 0。");
        }

        return next;
    }

    private static async Task<long> NextOriginSeqAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string deviceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COALESCE(MAX(origin_seq), 0) + 1
            FROM replication_ops
            WHERE origin_device_id=$deviceId
            """;
        command.Parameters.AddWithValue("$deviceId", deviceId);
        var next = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (next <= 0)
        {
            throw new InvalidOperationException("origin_seq 必须大于 0。");
        }

        return next;
    }

    private static async Task<long> LastInsertRowIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task<Dictionary<(string Table, string ItemId, string Field), RegisterState>> ReadCurrentRegistersAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ReplicationMutation> mutations,
        CancellationToken cancellationToken)
    {
        var registers = mutations
            .Where(mutation => mutation.Kind is "set" or "delete")
            .Select(mutation => (mutation.Table, mutation.ItemId, mutation.Field))
            .Distinct()
            .ToArray();
        if (registers.Length == 0)
        {
            return new Dictionary<(string, string, string), RegisterState>();
        }

        var placeholder = string.Join(", ", registers.Select((_, index) => $"($t{index}, $i{index}, $f{index})"));
        var result = new Dictionary<(string, string, string), RegisterState>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = string.Format(CultureInfo.InvariantCulture, RegisterFieldsSql, placeholder);
        for (var index = 0; index < registers.Length; index++)
        {
            command.Parameters.AddWithValue("$t" + index, registers[index].Table);
            command.Parameters.AddWithValue("$i" + index, registers[index].ItemId);
            command.Parameters.AddWithValue("$f" + index, registers[index].Field);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var table = reader.GetString(0);
            var itemId = reader.GetString(1);
            var field = reader.GetString(2);
            var opId = reader.GetString(5);
            var valueJson = await ReadValueJsonAsync(connection, transaction, opId, cancellationToken);
            result[(table, itemId, field)] = new RegisterState(opId, valueJson);
        }

        return result;
    }

    private static async Task<string> ReadValueJsonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value_json FROM replication_ops WHERE op_id=$opId";
        command.Parameters.AddWithValue("$opId", opId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task UpsertFieldVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        string field,
        long logicalVersion,
        string originDeviceId,
        string opId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO replication_field_versions(tbl, item_id, field, logical_version, origin_device_id, op_id)
            VALUES($table, $itemId, $field, $logicalVersion, $originDeviceId, $opId)
            ON CONFLICT(tbl, item_id, field) DO UPDATE SET
              logical_version=excluded.logical_version,
              origin_device_id=excluded.origin_device_id,
              op_id=excluded.op_id
            """;
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$logicalVersion", logicalVersion);
        command.Parameters.AddWithValue("$originDeviceId", originDeviceId);
        command.Parameters.AddWithValue("$opId", opId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record RegisterState(string OpId, string ValueJson)
    {
        public bool ValueEquals(JsonElement value) =>
            string.Equals(ValueJson, value.GetRawText(), StringComparison.Ordinal);
    }
}

/// <summary>CR-031：冻结复制面（设计 31 §5）的字段白名单。</summary>
internal static class ReplicationSurface
{
    private static readonly HashSet<string> ItemFields = new(StringComparer.Ordinal)
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static readonly HashSet<string> RecurrenceFields = new(StringComparer.Ordinal)
    {
        "enabled", "template", "rule", "lead_days", "next_due", "created_at",
    };

    private static readonly HashSet<string> ProgressNodeFields = new(StringComparer.Ordinal)
    {
        "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
        "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
        "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source",
    };

    private static readonly HashSet<string> DailyLogFields = new(StringComparer.Ordinal)
    {
        "front", "sections", "src_mtime", "imported_at",
    };

    public static void ValidateField(string table, string field)
    {
        if (string.Equals(field, "$entity", StringComparison.Ordinal)
            || string.Equals(field, "$event", StringComparison.Ordinal)
            || string.Equals(field, "$generation", StringComparison.Ordinal))
        {
            return;
        }

        var allowed = table switch
        {
            "items" => ItemFields,
            "recurrences" => RecurrenceFields,
            "progress_nodes" => ProgressNodeFields,
            "daily_logs" => DailyLogFields,
            _ => null,
        };
        if (allowed is null)
        {
            throw new ArgumentException($"不支持的复制表 '{table}'。");
        }

        if (!allowed.Contains(field))
        {
            throw new ArgumentException($"字段 '{table}.{field}' 不在冻结复制面内。");
        }
    }

    /// <summary>JSON 文本业务列按设计 31 §3.3 解析为 JSON 值，避免二次编码。</summary>
    public static bool IsJsonTextColumn(string table, string field)
    {
        if (string.Equals(field, "$entity", StringComparison.Ordinal)
            || string.Equals(field, "$event", StringComparison.Ordinal))
        {
            return false;
        }

        return (table, field) switch
        {
            ("items", "photos") => true,
            ("items", "tags") => true,
            ("items", "next_steps") => true,
            ("items", "rectify_photos") => true,
            ("progress_nodes", "gantt") => true,
            ("progress_nodes", "source") => true,
            ("recurrences", "template") => true,
            ("recurrences", "rule") => true,
            ("daily_logs", "front") => true,
            ("daily_logs", "sections") => true,
            _ => false,
        };
    }

    /// <summary>把业务值转成 value_json 的 JsonElement（文本→JSON 字符串；JSON 文本列→解析值；数字→数字）。</summary>
    public static JsonElement ValueElement(string table, string field, object value)
    {
        if (IsJsonTextColumn(table, field))
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            try
            {
                return JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
                // 列声明为 JSON 文本但内容不是 JSON（如 recurrences.rule="weekly:MON"）：
                // 按 §3.3 的文本标量分支落 JSON 字符串，不做双重编码也不报错。
                return JsonSerializer.SerializeToElement(text);
            }
        }

        return value switch
        {
            int or long or short or byte =>
                JsonSerializer.SerializeToElement(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            double or float or decimal =>
                JsonSerializer.SerializeToElement(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            _ => JsonSerializer.SerializeToElement(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
        };
    }
}
