using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// CR-033：冲突箱查询与 Writer 型恢复。查询走只读连接；恢复在写门 + 单一
/// immediate transaction 内完成：业务行经 DomainWriter 物化，新 op 由
/// ReplicationCollector + SqliteReplicationJournal 落盘，edit_log 记
/// source='win'/op='resolve_conflict'，冲突状态最后写。任一步失败全部回滚。
/// </summary>
internal sealed class SqliteSyncConflictService(SqliteConnectionFactory connections) : ISyncConflictService
{
    private const long MaxValueBytes = 1L * 1024 * 1024;

    public async Task<IReadOnlyList<SyncConflictRecord>> ListOpenAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT conflict_id, tbl, item_id, field, detected_at,
                   op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
                   op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
                   winner_op_id, loser_op_id, status, resolution, resolution_op_id, resolution_note, resolved_at
            FROM sync_conflicts
            WHERE status='open'
            ORDER BY detected_at DESC, conflict_id
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<SyncConflictRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SyncConflictRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetInt64(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetInt64(11),
                reader.GetString(12),
                reader.GetString(13),
                reader.GetString(14),
                reader.GetString(15),
                reader.GetString(16),
                reader.GetString(17),
                reader.GetString(18),
                reader.GetString(19)));
        }

        return rows;
    }

    public async Task<SyncConflictResolutionResult> ResolveAsync(
        SyncConflictResolutionRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SqliteWriteTransaction.RunAsync(
            connections,
            async (connection, transaction, token) =>
            {
                var conflict = await ReadConflictAsync(connection, transaction, request.ConflictId, token);
                if (conflict is null)
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                        $"冲突不存在：{request.ConflictId}");
                }

                if (!string.Equals(conflict.Status, "open", StringComparison.Ordinal))
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                        $"冲突不是 open：{request.ConflictId}（{conflict.Status}）");
                }

                var resolvedAt = request.ResolvedAt.ToOffset(TimeSpan.FromHours(8))
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
                var resolutionOpId = "";

                switch (request.Kind)
                {
                    case SyncConflictResolutionKind.KeepWinner:
                        // O10：keep_winner 也写审计行 —— 「每个首见操作恰好一条审计」口径此前在这两条路径上缺行。
                        await InsertKeepOrDismissAuditAsync(
                            connection, transaction, conflict, resolvedAt, token);
                        await UpdateResolutionAsync(
                            connection, transaction, request.ConflictId,
                            "resolved", "keep_winner", "", request.ResolutionNote, resolvedAt, token);
                        break;
                    case SyncConflictResolutionKind.Dismiss:
                        await InsertKeepOrDismissAuditAsync(
                            connection, transaction, conflict, resolvedAt, token);
                        await UpdateResolutionAsync(
                            connection, transaction, request.ConflictId,
                            "dismissed", "", "", request.ResolutionNote, resolvedAt, token);
                        break;
                    case SyncConflictResolutionKind.ReapplyLoser:
                    case SyncConflictResolutionKind.Custom:
                        resolutionOpId = await ApplyWriterResolutionAsync(
                            connection, transaction, conflict, request, resolvedAt, token);
                        break;
                    default:
                        throw new ReplicationV2ApplyException(
                            ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                            $"不支持的解决动作：{request.Kind}");
                }

                return new SyncConflictResolutionResult(
                    request.ConflictId,
                    request.Kind is SyncConflictResolutionKind.Dismiss ? "dismissed" : "resolved",
                    request.Kind switch
                    {
                        SyncConflictResolutionKind.KeepWinner => "keep_winner",
                        SyncConflictResolutionKind.ReapplyLoser => "reapply_loser",
                        SyncConflictResolutionKind.Custom => "custom",
                        _ => "",
                    },
                    resolutionOpId);
            },
            cancellationToken);
    }

    /// <summary>reapply_loser / custom：写门内重新核对 open 状态与当前寄存器，经 Writer 物化并落盘新 op。</summary>
    private static async Task<string> ApplyWriterResolutionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        StoredConflict conflict,
        SyncConflictResolutionRequest request,
        string resolvedAt,
        CancellationToken ct)
    {
        // CR-034 D4a：精确 progress_nodes/$plan/$generation 寄存器禁止单字段恢复。
        // 只按事务内刚读取的 sync_conflicts 行 tuple 判定；恢复旧计划必须走新的年度导入 generation。
        if (string.Equals(conflict.Table, "progress_nodes", StringComparison.Ordinal)
            && string.Equals(conflict.ItemId, "$plan", StringComparison.Ordinal)
            && string.Equals(conflict.Field, "$generation", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                "$generation 冲突只允许 keep_winner/dismiss；恢复旧计划必须通过新的年度导入 generation。");
        }

        if (string.Equals(conflict.Field, "$entity", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                "$entity 冲突只允许 keep_winner/dismiss；单字段恢复不足以构成完整实体批。");
        }

        if (string.Equals(conflict.Table, "timeline", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                "timeline 不形成字段冲突，禁止恢复。");
        }

        // 不信任 sync_conflicts 复制的载荷：按 op_a_id/op_b_id 重读 replication_ops 原始 op，
        // 逐字段核对 tbl/item_id/field/value_json/logical_version/origin_device_id。
        var opA = await ReadVerifiedOpAsync(
            connection, transaction, conflict, conflict.OpAId, conflict.OpAValueJson, conflict.OpALogicalVersion, conflict.OpAOriginDeviceId, ct);
        var opB = await ReadVerifiedOpAsync(
            connection, transaction, conflict, conflict.OpBId, conflict.OpBValueJson, conflict.OpBLogicalVersion, conflict.OpBOriginDeviceId, ct);

        // 当前 $entity 有效寄存器：删除态下普通字段恢复必须拒绝，不得复活已归档/已删行。
        var entityDeleted = await IsEntityDeletedAsync(connection, transaction, conflict.Table, conflict.ItemId, ct);
        if (entityDeleted)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"实体已删除，普通字段恢复被拒：{conflict.Table}/{conflict.ItemId}。");
        }

        // 目标值：reapply 用核对通过的 replication_ops 败方载荷；custom 用请求值。
        var loserValueJson = string.Equals(conflict.LoserOpId, conflict.OpAId, StringComparison.Ordinal)
            ? opA.ValueJson
            : opB.ValueJson;
        var targetJson = request.Kind == SyncConflictResolutionKind.ReapplyLoser
            ? loserValueJson
            : request.CustomValueJson;
        JsonElement target;
        try
        {
            using var document = JsonDocument.Parse(targetJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            target = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                "custom 必须是恰好一个合法 JSON 值。");
        }

        if ((long)Encoding.UTF8.GetByteCount(target.GetRawText()) > MaxValueBytes)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.LimitExceeded,
                "恢复值超过 1 MiB。");
        }

        ReplicationV2SegmentCodec.ValidateValueShape(conflict.Table, conflict.Field, "set", target);

        // 重新读取当前 field version 与对应 op；不得假定原 winner 仍是当前值。
        var current = await ReadCurrentRegisterAsync(connection, transaction, conflict.Table, conflict.ItemId, conflict.Field, ct);
        if (current is null)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"缺失当前 field version：{conflict.Table}/{conflict.ItemId}/{conflict.Field}。");
        }

        if (JsonElement.DeepEquals(current.Value, target))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                "目标 JSON 与当前有效值相同，拒绝恢复（不得伪造 resolution_op_id）。");
        }

        // closed-state 边界：已闭环不得重开；未闭环不得借单字段直接闭环。
        if (string.Equals(conflict.Table, "items", StringComparison.Ordinal)
            && string.Equals(conflict.Field, "status", StringComparison.Ordinal))
        {
            var currentClosed = current.Value.ValueKind == JsonValueKind.String
                && string.Equals(current.Value.GetString(), "已闭环", StringComparison.Ordinal);
            var targetClosed = target.ValueKind == JsonValueKind.String
                && string.Equals(target.GetString(), "已闭环", StringComparison.Ordinal);
            if (currentClosed && !targetClosed)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                    "items.status 已闭环时不得借冲突恢复重开。");
            }

            if (!currentClosed && targetClosed)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                    "未闭环时不得用单字段恢复直接闭环，必须走完整闭环组。");
            }
        }

        // 新 op：collector 预分配 op_id；journal 从当前 field version 自动写 base_op_id。
        var collector = new ReplicationCollector();
        var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(connection, transaction, ct);
        var newOpId = collector.AddRegister(
            conflict.Table,
            conflict.ItemId,
            conflict.Field,
            "set",
            target,
            resolvedAt);

        var operation = new ValidatedV2Operation(
            RelaySeq: 0,
            OpId: newOpId,
            OriginDeviceId: deviceId,
            OriginSeq: 0,
            BatchId: newOpId,
            Table: conflict.Table,
            ItemId: conflict.ItemId,
            Field: conflict.Field,
            Kind: "set",
            Value: target,
            LogicalVersion: 0,
            BaseOpId: "",
            CreatedAt: resolvedAt);
        var outcomes = new Dictionary<string, V2OpOutcome>(StringComparer.Ordinal)
        {
            [newOpId] = V2OpOutcome.Applied,
        };

        // 领域物化（普通字段路径）+ 复制落盘 + field version 前进，同事务。
        await SqliteReplicationV2DomainWriter.ApplyBatchAsync(
            connection, transaction, new[] { operation }, outcomes, entityDeleted: false, resolvedAt, ct);
        await FlushThenAuditResolutionAsync(
            connection, transaction, collector, conflict, current.Value.GetRawText(), target.GetRawText(), resolvedAt, ct);

        // 新 op 落盘且 field version 指向它之后，才把冲突改为 resolved。
        await UpdateResolutionAsync(
            connection, transaction, request.ConflictId,
            "resolved",
            request.Kind == SyncConflictResolutionKind.ReapplyLoser ? "reapply_loser" : "custom",
            newOpId,
            request.ResolutionNote,
            resolvedAt,
            ct);
        return newOpId;
    }

    private static async Task UpdateResolutionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string conflictId,
        string status,
        string resolution,
        string resolutionOpId,
        string note,
        string resolvedAt,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE sync_conflicts
            SET status=$status, resolution=$resolution, resolution_op_id=$resolutionOpId,
                resolution_note=$note, resolved_at=$resolvedAt
            WHERE conflict_id=$conflictId AND status='open'
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$resolution", resolution);
        command.Parameters.AddWithValue("$resolutionOpId", resolutionOpId);
        command.Parameters.AddWithValue("$note", note);
        command.Parameters.AddWithValue("$resolvedAt", resolvedAt);
        command.Parameters.AddWithValue("$conflictId", conflictId);
        if (await command.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"冲突不再是 open：{conflictId}");
        }
    }

    /// <summary>
    /// L-4：把「FlushAsync 必须先于解决审计写入」的顺序从约定固化为结构——
    /// 一个具名助手拥有两段顺序，调用方无法颠倒。审计 batch_id 与复制 op 同批。
    /// </summary>
    private static async Task FlushThenAuditResolutionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        StoredConflict conflict,
        string oldValueJson,
        string newValueJson,
        string resolvedAt,
        CancellationToken ct)
    {
        await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, ct);
        await InsertResolutionAuditAsync(
            connection, transaction, conflict, oldValueJson, newValueJson, resolvedAt, ct);
    }

    /// <summary>O10：keep_winner / dismiss 的审计行。winner 按 LWW（较高 logical_version 为胜）。</summary>
    private static async Task InsertKeepOrDismissAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        StoredConflict conflict,
        string resolvedAt,
        CancellationToken ct)
    {
        var winner = conflict.OpALogicalVersion >= conflict.OpBLogicalVersion
            ? conflict.OpAValueJson
            : conflict.OpBValueJson;
        var loser = conflict.OpALogicalVersion >= conflict.OpBLogicalVersion
            ? conflict.OpBValueJson
            : conflict.OpAValueJson;
        await InsertResolutionAuditAsync(
            connection, transaction, conflict, loser, winner, resolvedAt, ct);
    }

    private static async Task InsertResolutionAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        StoredConflict conflict,
        string oldValueJson,
        string newValueJson,
        string at,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', $tbl, $itemId, $field, 'resolve_conflict', $oldValue, $newValue, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$tbl", conflict.Table);
        command.Parameters.AddWithValue("$itemId", conflict.ItemId);
        command.Parameters.AddWithValue("$field", conflict.Field);
        command.Parameters.AddWithValue("$oldValue", oldValueJson);
        command.Parameters.AddWithValue("$newValue", newValueJson);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<StoredConflict?> ReadConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string conflictId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT conflict_id, tbl, item_id, field, detected_at,
                   op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
                   op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
                   winner_op_id, loser_op_id, status, resolution, resolution_op_id, resolution_note, resolved_at
            FROM sync_conflicts WHERE conflict_id=$conflictId
            """;
        command.Parameters.AddWithValue("$conflictId", conflictId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredConflict(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetInt64(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetInt64(11),
            reader.GetString(12),
            reader.GetString(13),
            reader.GetString(14),
            reader.GetString(15),
            reader.GetString(16),
            reader.GetString(17),
            reader.GetString(18),
            reader.GetString(19));
    }

    private static async Task<CurrentRegister?> ReadCurrentRegisterAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        string field,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT o.op_id, o.value_json, o.logical_version
            FROM replication_field_versions fv
            JOIN replication_ops o ON o.op_id = fv.op_id
            WHERE fv.tbl=$tbl AND fv.item_id=$itemId AND fv.field=$field
            """;
        command.Parameters.AddWithValue("$tbl", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        using var document = JsonDocument.Parse(reader.GetString(1));
        return new CurrentRegister(reader.GetString(0), document.RootElement.Clone(), reader.GetInt64(2));
    }

    /// <summary>按 op_id 重读 replication_ops 原始 op，并逐字段核对冲突行复制值；任一不一致即失败。</summary>
    private static async Task<DbOp> ReadVerifiedOpAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        StoredConflict conflict,
        string opId,
        string expectedValueJson,
        long expectedLogicalVersion,
        string expectedOriginDeviceId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT tbl, item_id, field, value_json, logical_version, origin_device_id
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"冲突 op 缺失于 replication_ops：{opId}");
        }

        var table = reader.GetString(0);
        var itemId = reader.GetString(1);
        var field = reader.GetString(2);
        var valueJson = reader.GetString(3);
        var logicalVersion = reader.GetInt64(4);
        var originDeviceId = reader.GetString(5);
        if (!string.Equals(table, conflict.Table, StringComparison.Ordinal)
            || !string.Equals(itemId, conflict.ItemId, StringComparison.Ordinal)
            || !string.Equals(field, conflict.Field, StringComparison.Ordinal)
            || !string.Equals(valueJson, expectedValueJson, StringComparison.Ordinal)
            || logicalVersion != expectedLogicalVersion
            || !string.Equals(originDeviceId, expectedOriginDeviceId, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                $"冲突复制载荷与 replication_ops 不一致：{opId}");
        }

        return new DbOp(table, itemId, field, valueJson, logicalVersion, originDeviceId);
    }

    /// <summary>重读当前 $entity 有效寄存器；kind=delete 即实体已删除（墓碑/归档态）。</summary>
    private static async Task<bool> IsEntityDeletedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string itemId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT o.kind
            FROM replication_field_versions fv
            JOIN replication_ops o ON o.op_id = fv.op_id
            WHERE fv.tbl=$tbl AND fv.item_id=$itemId AND fv.field='$entity'
            """;
        command.Parameters.AddWithValue("$tbl", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        var value = await command.ExecuteScalarAsync(ct);
        if (value is null or DBNull)
        {
            return false;
        }

        return string.Equals(Convert.ToString(value, CultureInfo.InvariantCulture), "delete", StringComparison.Ordinal);
    }

    private sealed record DbOp(
        string Table,
        string ItemId,
        string Field,
        string ValueJson,
        long LogicalVersion,
        string OriginDeviceId);

    private sealed record StoredConflict(
        string ConflictId,
        string Table,
        string ItemId,
        string Field,
        string DetectedAt,
        string OpAId,
        string OpAValueJson,
        long OpALogicalVersion,
        string OpAOriginDeviceId,
        string OpBId,
        string OpBValueJson,
        long OpBLogicalVersion,
        string OpBOriginDeviceId,
        string WinnerOpId,
        string LoserOpId,
        string Status,
        string Resolution,
        string ResolutionOpId,
        string ResolutionNote,
        string ResolvedAt);

    private sealed record CurrentRegister(string OpId, JsonElement Value, long LogicalVersion);
}
