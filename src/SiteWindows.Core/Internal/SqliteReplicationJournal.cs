using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    string CreatedAt,
    bool ForcePersist = false);

/// <summary>CR-031：一个领域事务的本地操作收集器。显式传给事务局部 helper，最外层提交前 flush 一次。</summary>
internal sealed class ReplicationCollector
{
    private readonly List<ReplicationMutation> _mutations = [];
    private readonly Dictionary<(string Table, string ItemId, string Field), int> _registerIndex =
        new();
    private bool _generationMarkerAdded;

    /// <summary>同一 SQLite 事务的本地审计与 replication_ops 共用的批标识。</summary>
    internal string BatchId { get; } = Guid.NewGuid().ToString("N");

    public bool HasMutations => _mutations.Count > 0;

    public IReadOnlyList<ReplicationMutation> Mutations => _mutations;

    /// <summary>记录 set/delete。同一 (tbl,item_id,field) 在同一事务内合并为最终语义值。
    /// 返回该操作的预分配 op_id；合并更新时返回既有 op_id。
    /// forcePersist：CR-034 完整 replacement 专用，跳过同值 no-op 过滤；合并时逻辑 OR。</summary>
    public string AddRegister(
        string table,
        string itemId,
        string field,
        string kind,
        JsonElement value,
        string createdAt,
        bool forcePersist = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (kind is not "set" and not "delete")
        {
            throw new ArgumentException($"register 操作只允许 set/delete：{kind}", nameof(kind));
        }

        // CR-034：$generation 寄存器只能由 AddPlanGenerationReplacement 创建 marker，
        // 通用 AddRegister 不得绕过窄 API 生成同寄存器污染。
        if (string.Equals(field, "$generation", StringComparison.Ordinal))
        {
            throw new ArgumentException("$generation 只能由 AddPlanGenerationReplacement 创建。", nameof(field));
        }

        // CR-034：$plan item 只能由 AddPlanGenerationReplacement 产生唯一 marker；
        // AddRegister 对任意表的 $plan item 一律拒绝。
        if (string.Equals(itemId, "$plan", StringComparison.Ordinal))
        {
            throw new ArgumentException("$plan item 只能由 AddPlanGenerationReplacement 创建。", nameof(itemId));
        }

        // CR-034：marker 已加入后，完整 batch 只允许 progress_nodes 节点寄存器；
        // item 还必须符合 wire key：非 $ 前缀、UTF-8 ≤ 128 字节（defense-in-depth）。
        if (_generationMarkerAdded)
        {
            if (!string.Equals(table, "progress_nodes", StringComparison.Ordinal))
            {
                throw new ArgumentException("marker 已加入后，AddRegister 只允许 progress_nodes 表。", nameof(table));
            }

            if (itemId.StartsWith('$') || Encoding.UTF8.GetByteCount(itemId) > 128)
            {
                throw new ArgumentException(
                    "marker 已加入后，progress_nodes item 必须非 $ 开头且 UTF-8 ≤ 128 字节。", nameof(itemId));
            }
        }

        ReplicationSurface.ValidateField(table, field);

        var key = (table, itemId, field);
        if (_registerIndex.TryGetValue(key, out var index))
        {
            var existing = _mutations[index];
            _mutations[index] = existing with
            {
                Kind = kind,
                Value = value,
                ForcePersist = existing.ForcePersist || forcePersist,
            };
            return existing.OperationId;
        }

        var opId = Guid.NewGuid().ToString("N");
        _registerIndex.Add(key, _mutations.Count);
        _mutations.Add(new ReplicationMutation(
            opId,
            table,
            itemId,
            field,
            kind,
            value,
            createdAt,
            forcePersist));
        return opId;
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

        // CR-034：marker 已加入后，完整 batch 只允许 progress_nodes，timeline append 一律拒绝。
        if (_generationMarkerAdded)
        {
            throw new ArgumentException("marker 已加入后，不得再添加 timeline append。");
        }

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

    private static readonly Regex GenerationIdPattern = new(
        @"\A[0-9a-f]{32}\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// CR-034 B3：记录年度计划代际 marker（progress_nodes/$plan/$generation/replace_generation）。
    /// 窄 API：不开放任意 kind。node_ids 按 StringComparer.Ordinal 排序后发出以获得确定性 JSON；
    /// 重复/非法 node id、非法 generation、双 marker 一律拒绝。空 node_ids 合法。
    /// </summary>
    public string AddPlanGenerationReplacement(
        string generation,
        IReadOnlyList<string>? nodeIds,
        string createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        if (!GenerationIdPattern.IsMatch(generation))
        {
            throw new ArgumentException("generation 必须是 32 位小写 hex。", nameof(generation));
        }

        if (_generationMarkerAdded)
        {
            throw new ArgumentException("一个 collector 只允许一个代际 marker。");
        }

        // CR-034：带 marker 的完整 batch 只能有 progress_nodes 且 item 非 $plan；
        // 已有 mutation 的 item 还必须符合 wire key（非 $ 前缀、UTF-8 ≤ 128）。
        // 混入 items/recurrences/daily_logs/timeline 等 mutation 时拒绝，且不得留下 marker。
        foreach (var mutation in _mutations)
        {
            if (!string.Equals(mutation.Table, "progress_nodes", StringComparison.Ordinal)
                || string.Equals(mutation.ItemId, "$plan", StringComparison.Ordinal)
                || mutation.ItemId.StartsWith('$')
                || Encoding.UTF8.GetByteCount(mutation.ItemId) > 128)
            {
                throw new ArgumentException(
                    "带 marker 的完整 batch 只能有 progress_nodes 且 item 非 $plan、非 $ 前缀、UTF-8 ≤ 128 字节；"
                    + "已有非法 mutation 时禁止添加 marker。");
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in nodeIds ?? [])
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (id.StartsWith('$'))
            {
                throw new ArgumentException($"节点 ID 不得以 $ 开头：{id}", nameof(nodeIds));
            }

            if (Encoding.UTF8.GetByteCount(id) > 128)
            {
                throw new ArgumentException($"节点 ID UTF-8 超 128 字节：{id}", nameof(nodeIds));
            }

            if (!seen.Add(id))
            {
                throw new ArgumentException($"节点 ID 重复：{id}", nameof(nodeIds));
            }
        }

        var sorted = seen.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var value = JsonSerializer.SerializeToElement(new
        {
            plan_generation_id = generation,
            node_ids = sorted,
        });
        var opId = Guid.NewGuid().ToString("N");
        _generationMarkerAdded = true;
        _mutations.Add(new ReplicationMutation(
            opId,
            "progress_nodes",
            "$plan",
            "$generation",
            "replace_generation",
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
    private sealed class TransactionBatch
    {
        public string BatchId { get; set; } = "";
    }

    private static readonly ConditionalWeakTable<SqliteTransaction, TransactionBatch> TransactionBatches = new();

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

        // CR-034：marker batch 的事务身份还包括同一 created_at。只要本批含 replace_generation，
        // 所有 mutations 必须共享同一 created_at；在任何数据库读取/普通 no-op 过滤前验证，
        // 不一致即抛异常由调用方整体回滚。无 marker 的 CR-031 普通 batch 行为不变。
        if (mutations.Any(mutation => string.Equals(mutation.Kind, "replace_generation", StringComparison.Ordinal)))
        {
            var batchCreatedAt = mutations[0].CreatedAt;
            if (mutations.Any(mutation => !string.Equals(mutation.CreatedAt, batchCreatedAt, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "marker batch 所有 mutation 必须共享同一 created_at（实际不一致）。");
            }
        }

        var currentRegisters = await ReadCurrentRegistersAsync(
            connection, transaction, mutations, cancellationToken);
        var persistedMutations = mutations
            .Where(mutation => mutation.Kind is not ("set" or "delete")
                || mutation.ForcePersist
                || !currentRegisters.TryGetValue(
                    (mutation.Table, mutation.ItemId, mutation.Field),
                    out var current)
                || !current.ValueEquals(mutation.Value))
            .ToArray();
        if (persistedMutations.Length == 0)
        {
            return;
        }

        // CR-034 C：任何 INSERT 前的防御性协议硬上限预检（单一事实来源 ReplicationV2Limits）。
        // 只检查实际发出的 persistedMutations——被 no-op 过滤的 mutation 不进 wire，不计入限制。
        // 普通非 marker batch 除非超协议硬上限，否则行为不变。
        ReplicationV2Limits.PreflightBatch(persistedMutations);

        var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
            connection, transaction, cancellationToken);
        var batchId = GetOrCreateAuditBatchId(transaction, collector);
        var logicalVersion = await NextLogicalVersionAsync(connection, transaction, cancellationToken);
        var nextOriginSeq = await NextOriginSeqAsync(connection, transaction, deviceId, cancellationToken);

        var relaySequences = new List<RecordedReplicationOperation>(persistedMutations.Length);
        foreach (var mutation in persistedMutations)
        {
            if (nextOriginSeq >= long.MaxValue)
            {
                throw new InvalidOperationException("origin_seq 耗尽，复制写入停止。");
            }
            var isRegister = mutation.Kind is "set" or "delete";
            var isGenerationMarker = string.Equals(mutation.Kind, "replace_generation", StringComparison.Ordinal);

            // CR-034 B3：marker 作为特殊寄存器——base_op_id 指向 flush 前有效上一 marker（首代为空），
            // 并写 field_versions(progress_nodes,$plan,$generation)。
            var baseOpId = (isRegister || isGenerationMarker)
                && currentRegisters.TryGetValue(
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

            if (isRegister || isGenerationMarker)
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
            nextOriginSeq++;
        }
    }

    /// <summary>
    /// 为一个写事务分配审计批标识。带 collector 的路径必须在任何审计写入前绑定，
    /// 以保证后续 replication_ops 使用同一个 batch_id；无复制面可懒分配。
    /// </summary>
    internal static string GetOrCreateAuditBatchId(
        SqliteTransaction transaction,
        ReplicationCollector? collector = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var state = TransactionBatches.GetOrCreateValue(transaction);
        if (collector is not null)
        {
            if (string.IsNullOrEmpty(state.BatchId))
            {
                state.BatchId = collector.BatchId;
            }
            else if (!string.Equals(state.BatchId, collector.BatchId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("同一 SQLite 事务的审计 batch_id 与 replication collector 不一致。");
            }
        }

        if (string.IsNullOrEmpty(state.BatchId))
        {
            state.BatchId = Guid.NewGuid().ToString("N");
        }

        return state.BatchId;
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
            .Where(mutation => mutation.Kind is "set" or "delete" or "replace_generation")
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

    private static readonly string[] ProgressNodeFieldList =
    {
        "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
        "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
        "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source", "plan_generation_id",
    };

    private static readonly HashSet<string> ProgressNodeFieldSet =
        new(ProgressNodeFieldList, StringComparer.Ordinal);

    /// <summary>进度节点冻结 21 字段的唯一有序来源。</summary>
    public static IReadOnlyList<string> ProgressNodeFields => ProgressNodeFieldList;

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
            "progress_nodes" => ProgressNodeFieldSet,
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
