using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// CR-032：协议 2.0 不可变分段的接收/合并引擎。Core-only，不联网、不发布、不激活。
/// 全量校验在写门外完成；门内单事务按 设计37 §4 顺序执行，游标最后写。
/// </summary>
internal sealed class SqliteReplicationV2MergeService(SqliteConnectionFactory connections) : IReplicationV2MergeService
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public async Task<ReplicationV2ApplyResult> ApplySegmentAsync(
        ReplicationV2ApplyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedPeerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedEndpointGeneration);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedFileName);

        // 写门外全量校验：任何失败都不触碰数据库。
        var segment = ReplicationV2SegmentCodec.Validate(
            request.SegmentUtf8,
            request.ExpectedPeerId,
            request.ExpectedEndpointGeneration,
            request.ExpectedFileName,
            request.PeerFirstRelaySeq);

        // ──────────────────────────────────────────────────────────────────────────────
        // CR-034 阶段 D-1：段内 batch identity guard。同一 batch_id 代表一个 domain transaction；
        // 段内同 batch 所有 op 必须共享 (origin_device_id, logical_version, created_at)。
        // 运行于 codec 校验之后、临时 generation 安全门之前；所有 batch 都检查，不只 marker。
        // ──────────────────────────────────────────────────────────────────────────────
        ValidateSegmentBatchIdentities(segment);

        // ──────────────────────────────────────────────────────────────────────────────
        // CR-034 阶段 D-3a 安全门：只验证完整 marker batch 的跨 operation 结构（残缺/双
        // marker/重复寄存器等以 DomainInvariantViolation 返回，零写入）。普通代际锚 segment
        // 与 marker batch 外的普通 progress_nodes batch 不再整段拒绝，由事务内代际 barrier
        // 逐 op 分类（current=null 走 CR-032 legacy；current 存在按 D-1 resolver 归属）。
        // 必须位于 SqliteWriteGate/任何 INSERT/UPDATE 之前；不得静默忽略、不得返回成功。
        // ──────────────────────────────────────────────────────────────────────────────
        ApplyGenerationProtocolSafetyGate(segment);

        var applyTime = request.AppliedAt.ToOffset(ChinaOffset)
            .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                await VerifySchemaAsync(connection, transaction, cancellationToken);

                var cursor = await ReadCursorAsync(connection, transaction, request.ExpectedPeerId, cancellationToken);
                var previousCursor = cursor?.RelayCursor ?? 0;
                if (cursor is not null)
                {
                    if (!string.Equals(cursor.EndpointGeneration, request.ExpectedEndpointGeneration, StringComparison.Ordinal))
                    {
                        throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.GenerationMismatch, "游标 generation 与分段不一致。");
                    }

                    if (!string.Equals(cursor.ProtocolVersion, "2.0", StringComparison.Ordinal))
                    {
                        throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.CursorStateCorruption, "游标 protocol_version 损坏。");
                    }
                }

                // 游标饱和边界：cursor 已达 Int64.MaxValue 时不得做 +1（溢出回绕会误报 reset）。
                var nextCursor = previousCursor == long.MaxValue ? long.MaxValue : previousCursor + 1;

                if (nextCursor < request.PeerFirstRelaySeq)
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.ResetRequired,
                        "本机落后于 peer head，需要 reset。",
                        resetRequired: true,
                        expectedRelaySeq: nextCursor);
                }

                if (segment.FromRelaySeq > nextCursor)
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.CursorGap,
                        $"分段起点 {segment.FromRelaySeq} 与游标 {previousCursor} 之间存在缺口。");
                }

                if (segment.FromRelaySeq <= previousCursor && previousCursor < segment.ToRelaySeq)
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.CursorOverlap, "分段与已消费范围部分重叠。");
                }

                // ── CR-034 阶段 D-1：数据库 batch identity guard。位于 cursor 校验之后、任何
                //    InsertOperationAsync 之前，且覆盖 replay（to <= previousCursor）路径——
                //    库内同 batch_id 若存在身份不一致的污染 row，即使旧段重放也必须 OIC hard stop。
                await ValidateDatabaseBatchIdentitiesAsync(connection, transaction, segment, cancellationToken);

                if (segment.ToRelaySeq <= previousCursor)
                {
                    // 旧段重放：门内核实每个操作都已存在且不可变载荷一致；零写入。
                    foreach (var operation in segment.Operations)
                    {
                        if (!await StoredIdenticalAsync(connection, transaction, operation, cancellationToken))
                        {
                            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.CursorStateCorruption, "游标之后缺少已消费操作。");
                        }
                    }

                    transaction.Commit();
                    return new ReplicationV2ApplyResult(
                        request.ExpectedPeerId,
                        request.ExpectedEndpointGeneration,
                        previousCursor,
                        previousCursor,
                        Skipped: true,
                        InsertedOperationCount: 0,
                        DuplicateOperationCount: segment.Operations.Count,
                        AppliedRegisterCount: 0,
                        TimelineAddedCount: 0,
                        RetainedStaleCount: 0,
                        BlockedByDeleteCount: 0,
                        Conflicts: []);
                }

                // 身份去重：op_id 与 (origin_device_id, origin_seq) 双唯一；先插全部首见操作。
                var firstSeen = new List<ValidatedV2Operation>();
                var firstSeenIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var operation in segment.Operations)
                {
                    if (await StoredIdenticalAsync(connection, transaction, operation, cancellationToken))
                    {
                        continue;
                    }

                    if (await IdentityCollidesAsync(connection, transaction, operation, cancellationToken))
                    {
                        throw new ReplicationV2ApplyException(
                            ReplicationV2ApplyErrorCode.OperationIdentityConflict,
                            $"操作身份冲突：{operation.OpId}");
                    }

                    firstSeen.Add(operation);
                    firstSeenIds.Add(operation.OpId);
                }

                if (firstSeen.Count > 0)
                {
                    var capacity = await ReadRelayCounterAsync(connection, transaction, cancellationToken);
                    if (capacity < firstSeen.Count)
                    {
                        throw new ReplicationV2ApplyException(
                            ReplicationV2ApplyErrorCode.CounterExhausted,
                            $"relay 计数已耗尽（剩余 {capacity}），无法容纳本段 {firstSeen.Count} 个操作。");
                    }

                    foreach (var operation in firstSeen)
                    {
                        await InsertOperationAsync(connection, transaction, operation, cancellationToken);
                    }
                }

                var effective = await ReadEffectiveRegistersAsync(connection, transaction, segment, cancellationToken);
                var outcomeByOp = new Dictionary<string, V2OpOutcome>(StringComparer.Ordinal);
                var conflicts = new List<ReplicationV2ConflictCandidate>();
                var pendingBatches = segment.Operations
                    .GroupBy(op => op.BatchId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

                var appliedRegisters = 0;
                var timelineAdded = 0;
                var retainedStale = 0;
                var blockedByDelete = 0;

                foreach (var operation in segment.Operations)
                {
                    if (!pendingBatches.Remove(operation.BatchId, out var batchOps))
                    {
                        continue;
                    }

                    // ── CR-034 阶段 D-2：完整 marker batch 走专用原子 winner/loser replacement，
                    //    不进入普通节点 LWW/entity/closure 物化路径。 ──
                    if (batchOps.Any(IsMarker))
                    {
                        var validated = ReplicationV2GenerationBatch.Validate(batchOps);
                        var generationResult = await ApplyGenerationBatchAsync(
                            connection, transaction, batchOps, validated, firstSeenIds, effective,
                            outcomeByOp, conflicts, applyTime, cancellationToken);
                        appliedRegisters += generationResult.AppliedRegisters;
                        retainedStale += generationResult.RetainedStale;
                        continue;
                    }

                    // ── CR-034 阶段 D-3a：普通 progress_nodes 操作的代际 barrier。──
                    // 在所有 first-seen ops 已插入、本 batch 分类之前读取当时 current generation
                    // （只由 marker FV + 原 op payload 决定，绝不读业务 plan_generation_id）。
                    // current 为 null → 完整走 CR-032 legacy 路径；current 存在时，每个
                    // first-seen progress op 必须先经 D-1 resolver 精确归属 current，否则直接
                    // RetainedStale：不调用 LWW、不加 conflict、不更新 effective。其他表不受 barrier。
                    string? currentGeneration = null;
                    if (batchOps.Any(op => firstSeenIds.Contains(op.OpId) && IsProgressNode(op)))
                    {
                        currentGeneration = await SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
                            connection, transaction, cancellationToken);
                    }

                    // 1) 分类（仅首见操作）。timeline append 按 event_id 唯一性无条件 union，不进寄存器并发。
                    foreach (var op in batchOps.Where(op => firstSeenIds.Contains(op.OpId)))
                    {
                        if (string.Equals(op.Table, "timeline", StringComparison.Ordinal))
                        {
                            outcomeByOp[op.OpId] = V2OpOutcome.Applied;
                            continue;
                        }

                        if (currentGeneration is not null && IsProgressNode(op))
                        {
                            var operationGeneration = await SqliteReplicationV2GenerationResolver
                                .ResolveOperationGenerationAsync(connection, transaction, op, cancellationToken);
                            if (!string.Equals(operationGeneration, currentGeneration, StringComparison.Ordinal))
                            {
                                outcomeByOp[op.OpId] = V2OpOutcome.RetainedStale;
                                continue;
                            }
                        }

                        var registerKey = RegisterKey(op.Table, op.ItemId, op.Field);
                        effective.TryGetValue(registerKey, out var currentOpId);
                        var outcome = await ClassifyAsync(
                            connection, transaction, op, currentOpId, conflicts, cancellationToken);
                        outcomeByOp[op.OpId] = outcome;
                        if (outcome is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
                        {
                            effective[registerKey] = op.OpId;
                        }
                    }

                    // 2) 实体状态与领域物化按实体分组：同一 batch 允许混有多个实体的操作
                    //    （本地捕获同一事务的跨实体改动），各实体独立解析删除态并物化。
                    //    timeline append 按 event_id 无条件 union，且必须在同批域操作之后物化。
                    var timelineOps = batchOps.Where(op => string.Equals(op.Table, "timeline", StringComparison.Ordinal)).ToList();
                    var domainOps = batchOps.Where(op => !string.Equals(op.Table, "timeline", StringComparison.Ordinal)).ToList();
                    var entityGroups = domainOps
                        .GroupBy(op => (op.Table, op.ItemId))
                        .Select(group => group.ToList())
                        .ToList();

                    foreach (var entityOps in entityGroups)
                    {
                        var entityDeleted = await ResolveEntityDeletedAsync(
                            connection, transaction, entityOps, outcomeByOp, firstSeenIds, effective, cancellationToken);

                        // 3) 闭环组一致性：status=已闭环 胜出时整组强制应用。
                        await ApplyClosureGroupAsync(
                            connection, transaction, entityOps, outcomeByOp, firstSeenIds, effective, cancellationToken);

                        // 4) 已删除实体的普通字段 → blocked。
                        if (entityDeleted)
                        {
                            foreach (var op in entityOps.Where(op => firstSeenIds.Contains(op.OpId)))
                            {
                                if (string.Equals(op.Field, "$entity", StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                if (outcomeByOp[op.OpId] is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
                                {
                                    outcomeByOp[op.OpId] = V2OpOutcome.BlockedByDelete;
                                    blockedByDelete++;
                                    var registerKey = RegisterKey(op.Table, op.ItemId, op.Field);
                                    effective.Remove(registerKey);
                                }
                            }
                        }

                        // 5) 领域物化（跳过重复操作）。D-3b：把本批处理时的 marker FV current 传入
                        //    DomainWriter，供 progress_nodes create/restore 的 20/21 条件完整性判定。
                        if (entityOps.Count > 0)
                        {
                            var domain = await SqliteReplicationV2DomainWriter.ApplyBatchAsync(
                                connection,
                                transaction,
                                entityOps,
                                outcomeByOp,
                                entityDeleted,
                                applyTime,
                                cancellationToken,
                                currentGeneration);
                            timelineAdded += domain.TimelineAdded;
                        }
                    }

                    // 同批 timeline append 在所有域操作之后物化，父事项才存在。
                    if (timelineOps.Count > 0)
                    {
                        var timelineDomain = await SqliteReplicationV2DomainWriter.ApplyBatchAsync(
                            connection, transaction, timelineOps, outcomeByOp, entityDeleted: false, applyTime, cancellationToken);
                        timelineAdded += timelineDomain.TimelineAdded;
                    }

                    // 6) 有效寄存器物化：applied 的 set/delete（含 $entity）更新 field_versions。
                    foreach (var op in domainOps.Where(op => firstSeenIds.Contains(op.OpId)))
                    {
                        if (string.Equals(op.Table, "timeline", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (outcomeByOp[op.OpId] is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
                        {
                            await UpsertFieldVersionAsync(connection, transaction, op, cancellationToken);
                            appliedRegisters++;
                        }
                        else if (outcomeByOp[op.OpId] == V2OpOutcome.RetainedStale)
                        {
                            retainedStale++;
                        }
                    }
                }

                // 7) 审计：每个首见操作恰好一行。
                foreach (var operation in firstSeen)
                {
                    await InsertAuditAsync(
                        connection, transaction, operation, outcomeByOp[operation.OpId], applyTime, cancellationToken);
                }

                // 7.5) 冲突持久化：与审计/ops/领域/field_versions 同一事务，cursor 之前。
                foreach (var conflict in conflicts)
                {
                    await PersistConflictAsync(connection, transaction, conflict, request.AppliedAt, cancellationToken);
                }

                // 8) 游标最后写。
                await UpsertCursorAsync(
                    connection, transaction, request.ExpectedPeerId, request.ExpectedEndpointGeneration, segment.ToRelaySeq, cancellationToken);

                transaction.Commit();
                return new ReplicationV2ApplyResult(
                    request.ExpectedPeerId,
                    request.ExpectedEndpointGeneration,
                    previousCursor,
                    segment.ToRelaySeq,
                    Skipped: false,
                    InsertedOperationCount: firstSeen.Count,
                    DuplicateOperationCount: segment.Operations.Count - firstSeen.Count,
                    AppliedRegisterCount: appliedRegisters,
                    TimelineAddedCount: timelineAdded,
                    RetainedStaleCount: retainedStale,
                    BlockedByDeleteCount: blockedByDelete,
                    Conflicts: conflicts);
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

    /// <summary>
    /// CR-034 阶段 D-2：完整 marker batch 的原子 winner/loser 物化。
    /// marker 只按冻结 ancestor/总序分类（复用 ClassifyAsync，但只对 marker 调用）；barrier 胜负决定整批。
    /// - winner：调用 DomainWriter 的专用整代 replace（节点替换/tombstone/FV 全在同一事务）；
    /// - loser（conflict_loser / retained_stale）：全部 first-seen ops 只落 replication_ops + audit retained，
    ///   任何业务行、tombstone、节点 field version 都不得改变；真并发只产一条 $plan/$generation 冲突。
    /// 重复 marker（已是 current op）只计 duplicate/推进 peer cursor，不重复 domain/audit/conflict。
    /// </summary>
    private static async Task<GenerationBatchApplyResult> ApplyGenerationBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ValidatedV2Operation> batchOps,
        ValidatedGenerationBatch validated,
        ISet<string> firstSeenIds,
        IDictionary<string, string> effective,
        IDictionary<string, V2OpOutcome> outcomeByOp,
        ICollection<ReplicationV2ConflictCandidate> conflicts,
        string applyTime,
        CancellationToken ct)
    {
        var marker = batchOps.Single(IsMarker);
        var firstSeenInBatch = batchOps.Where(op => firstSeenIds.Contains(op.OpId)).ToArray();

        if (!firstSeenIds.Contains(marker.OpId))
        {
            foreach (var op in firstSeenInBatch)
            {
                outcomeByOp[op.OpId] = V2OpOutcome.RetainedStale;
            }

            return new GenerationBatchApplyResult(0, firstSeenInBatch.Length);
        }

        var markerKey = RegisterKey("progress_nodes", "$plan", "$generation");
        effective.TryGetValue(markerKey, out var currentOpId);
        var markerOutcome = await ClassifyAsync(connection, transaction, marker, currentOpId, conflicts, ct);
        outcomeByOp[marker.OpId] = markerOutcome;

        if (markerOutcome is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
        {
            effective[markerKey] = marker.OpId;
            var written = await SqliteReplicationV2DomainWriter.ReplaceProgressNodesGenerationAsync(
                connection, transaction, validated, marker, batchOps, applyTime, ct);
            foreach (var op in firstSeenInBatch)
            {
                if (!string.Equals(op.OpId, marker.OpId, StringComparison.Ordinal))
                {
                    outcomeByOp[op.OpId] = V2OpOutcome.Applied;
                    effective[RegisterKey(op.Table, op.ItemId, op.Field)] = op.OpId;
                }
            }

            return new GenerationBatchApplyResult(written, 0);
        }

        // loser：所有子 ops 一律 retained_stale，零 domain/audit-token 之外的改写。
        foreach (var op in firstSeenInBatch)
        {
            if (!string.Equals(op.OpId, marker.OpId, StringComparison.Ordinal))
            {
                outcomeByOp[op.OpId] = V2OpOutcome.RetainedStale;
            }
        }

        return new GenerationBatchApplyResult(0, firstSeenInBatch.Length);
    }

    private sealed record GenerationBatchApplyResult(int AppliedRegisters, int RetainedStale);

    private static async Task<bool> ResolveEntityDeletedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ValidatedV2Operation> batchOps,
        IReadOnlyDictionary<string, V2OpOutcome> outcomeByOp,
        ISet<string> firstSeenIds,
        IReadOnlyDictionary<string, string> effective,
        CancellationToken ct)
    {
        var entityOp = batchOps.FirstOrDefault(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal));
        if (entityOp is not null && firstSeenIds.Contains(entityOp.OpId))
        {
            if (outcomeByOp[entityOp.OpId] is V2OpOutcome.Applied or V2OpOutcome.ConflictWinner)
            {
                return string.Equals(entityOp.Kind, "delete", StringComparison.Ordinal);
            }
        }

        var entityKey = RegisterKey(batchOps[0].Table, batchOps[0].ItemId, "$entity");
        if (effective.TryGetValue(entityKey, out var effectiveEntityOpId))
        {
            var kind = await ReadOpKindAsync(connection, transaction, effectiveEntityOpId, ct);
            return string.Equals(kind, "delete", StringComparison.Ordinal);
        }

        return false;
    }

    private static async Task ApplyClosureGroupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ValidatedV2Operation> batchOps,
        IDictionary<string, V2OpOutcome> outcomeByOp,
        ISet<string> firstSeenIds,
        IDictionary<string, string> effective,
        CancellationToken ct)
    {
        var statusOp = batchOps.FirstOrDefault(op =>
            string.Equals(op.Table, "items", StringComparison.Ordinal)
            && string.Equals(op.Field, "status", StringComparison.Ordinal)
            && firstSeenIds.Contains(op.OpId));
        if (statusOp is null || outcomeByOp[statusOp.OpId] is not (V2OpOutcome.Applied or V2OpOutcome.ConflictWinner))
        {
            return;
        }

        if (statusOp.Value.ValueKind != JsonValueKind.String
            || !string.Equals(statusOp.Value.GetString(), "已闭环", StringComparison.Ordinal))
        {
            return;
        }

        foreach (var required in new[] { "result", "closed_at", "closed_by" })
        {
            var groupOp = batchOps.FirstOrDefault(op =>
                string.Equals(op.Table, "items", StringComparison.Ordinal)
                && string.Equals(op.Field, required, StringComparison.Ordinal));
            if (groupOp is null)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.DomainInvariantViolation,
                    $"闭环批缺少 {required}。");
            }

            outcomeByOp[groupOp.OpId] = V2OpOutcome.Applied;
            effective[RegisterKey(groupOp.Table, groupOp.ItemId, groupOp.Field)] = groupOp.OpId;
        }
    }

    private static async Task<long> ReadRelayCounterAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='sqlite_sequence')";
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
        {
            return long.MaxValue;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT seq FROM sqlite_sequence WHERE name='replication_ops'";
        var value = await command.ExecuteScalarAsync(ct);
        var seq = value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return seq >= long.MaxValue ? 0 : long.MaxValue - seq;
    }

    private static async Task<V2OpOutcome> ClassifyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation incoming,
        string? currentOpId,
        ICollection<ReplicationV2ConflictCandidate> conflicts,
        CancellationToken ct)
    {
        if (currentOpId is null)
        {
            return V2OpOutcome.Applied;
        }

        // items.status 闭环单调规则在祖先判定之后应用：非闭环操作在闭环有效态下
        // 无论后继/祖先/并发都不得重开（后继与祖先 → retained_stale；并发 → closed_state 冲突败者）。
        var isStatus = string.Equals(incoming.Table, "items", StringComparison.Ordinal)
                       && string.Equals(incoming.Field, "status", StringComparison.Ordinal);

        var incomingReachesCurrent = await ChainReachesAsync(
            connection, transaction, incoming.OpId, currentOpId, incoming.Table, incoming.ItemId, incoming.Field, ct);
        if (incomingReachesCurrent)
        {
            if (isStatus && !IsClosedValue(incoming.Value)
                && await OpValueEqualsAsync(connection, transaction, currentOpId, "已闭环", ct))
            {
                return V2OpOutcome.RetainedStale;
            }

            return V2OpOutcome.Applied;
        }

        var currentReachesIncoming = await ChainReachesAsync(
            connection, transaction, currentOpId, incoming.OpId, incoming.Table, incoming.ItemId, incoming.Field, ct);
        if (currentReachesIncoming)
        {
            return V2OpOutcome.RetainedStale;
        }

        // 真并发。
        if (isStatus)
        {
            var incomingClosed = IsClosedValue(incoming.Value);
            var currentClosed = await OpValueEqualsAsync(connection, transaction, currentOpId, "已闭环", ct);
            if (incomingClosed != currentClosed)
            {
                var winner = incomingClosed ? incoming.OpId : currentOpId;
                var loser = incomingClosed ? currentOpId : incoming.OpId;
                conflicts.Add(await BuildConflictAsync(connection, transaction, incoming, currentOpId, winner, loser, "closed_state", ct));
                return incomingClosed ? V2OpOutcome.ConflictWinner : V2OpOutcome.ConflictLoser;
            }
        }

        var currentTuple = await ReadOpTupleAsync(connection, transaction, currentOpId, ct);
        var incomingWins = CompareTuple(
            (incoming.LogicalVersion, incoming.OriginDeviceId, incoming.OpId),
            currentTuple) > 0;
        if (incomingWins)
        {
            conflicts.Add(await BuildConflictAsync(connection, transaction, incoming, currentOpId, incoming.OpId, currentOpId, "lww", ct));
            return V2OpOutcome.ConflictWinner;
        }

        conflicts.Add(await BuildConflictAsync(connection, transaction, incoming, currentOpId, currentOpId, incoming.OpId, "lww", ct));
        return V2OpOutcome.ConflictLoser;
    }

    private static async Task<ReplicationV2ConflictCandidate> BuildConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation incoming,
        string? currentOpId,
        string winnerOpId,
        string loserOpId,
        string reason,
        CancellationToken ct)
    {
        var winnerValue = winnerOpId == incoming.OpId
            ? incoming.Value.GetRawText()
            : await ReadOpValueAsync(connection, transaction, winnerOpId, ct);
        var loserValue = loserOpId == incoming.OpId
            ? incoming.Value.GetRawText()
            : await ReadOpValueAsync(connection, transaction, loserOpId, ct);
        var opA = string.CompareOrdinal(winnerOpId, loserOpId) < 0 ? winnerOpId : loserOpId;
        var opB = string.CompareOrdinal(winnerOpId, loserOpId) < 0 ? loserOpId : winnerOpId;
        return new ReplicationV2ConflictCandidate(
            incoming.Table,
            incoming.ItemId,
            incoming.Field,
            opA,
            opB,
            winnerOpId,
            loserOpId,
            winnerValue,
            loserValue,
            reason);
    }

    private static bool IsClosedValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "已闭环", StringComparison.Ordinal);

    /// <summary>CR-033：规范化冲突行持久化。conflict_id 只由 (tbl,item_id,field,op_a_id,op_b_id) 决定，
    /// 同一 pair 幂等（不改首次 detected_at、不重开 resolved/dismissed）；已存在同 ID 行逐字段核对不可变载荷。</summary>
    private static async Task PersistConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationV2ConflictCandidate conflict,
        DateTimeOffset appliedAt,
        CancellationToken ct)
    {
        var conflictId = ComputeConflictId(conflict.Table, conflict.ItemId, conflict.Field, conflict.OpAId, conflict.OpBId);
        var detectedAt = appliedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

        // 从 replication_ops 读取 A/B 的 value、logical_version、origin_device_id，不信任 UI/推断。
        var opA = await ReadOpPayloadAsync(connection, transaction, conflict.OpAId, ct);
        var opB = await ReadOpPayloadAsync(connection, transaction, conflict.OpBId, ct);
        if (opA is null || opB is null)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.OperationIdentityConflict,
                $"冲突操作缺失于 replication_ops：{conflict.OpAId}/{conflict.OpBId}");
        }

        var existing = await ReadConflictIdentityAsync(connection, transaction, conflictId, ct);
        if (existing is not null)
        {
            // 已存在：完整核对全部不可变身份/载荷（tbl/item_id/field/双方 payload 字段/winner/loser）。
            // detected_at/status/resolution 等可变或本地字段不参与。任一不一致 → 结构化失败并整段回滚。
            var verified = string.Equals(existing.Table, conflict.Table, StringComparison.Ordinal)
                && string.Equals(existing.ItemId, conflict.ItemId, StringComparison.Ordinal)
                && string.Equals(existing.Field, conflict.Field, StringComparison.Ordinal)
                && string.Equals(existing.OpAId, conflict.OpAId, StringComparison.Ordinal)
                && string.Equals(existing.OpAValueJson, opA.ValueJson, StringComparison.Ordinal)
                && existing.OpALogicalVersion == opA.LogicalVersion
                && string.Equals(existing.OpAOriginDeviceId, opA.OriginDeviceId, StringComparison.Ordinal)
                && string.Equals(existing.OpBId, conflict.OpBId, StringComparison.Ordinal)
                && string.Equals(existing.OpBValueJson, opB.ValueJson, StringComparison.Ordinal)
                && existing.OpBLogicalVersion == opB.LogicalVersion
                && string.Equals(existing.OpBOriginDeviceId, opB.OriginDeviceId, StringComparison.Ordinal)
                && string.Equals(existing.WinnerOpId, conflict.WinnerOpId, StringComparison.Ordinal)
                && string.Equals(existing.LoserOpId, conflict.LoserOpId, StringComparison.Ordinal);
            if (!verified)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.OperationIdentityConflict,
                    $"冲突身份不可变载荷不一致：{conflictId}");
            }

            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO sync_conflicts(
              conflict_id, tbl, item_id, field, detected_at,
              op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
              op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
              winner_op_id, loser_op_id,
              status, resolution, resolution_op_id, resolution_note, resolved_at)
            VALUES(
              $conflictId, $tbl, $itemId, $field, $detectedAt,
              $opAId, $opAValueJson, $opALogicalVersion, $opAOriginDeviceId,
              $opBId, $opBValueJson, $opBLogicalVersion, $opBOriginDeviceId,
              $winnerOpId, $loserOpId,
              'open', '', '', '', '')
            """;
        command.Parameters.AddWithValue("$conflictId", conflictId);
        command.Parameters.AddWithValue("$tbl", conflict.Table);
        command.Parameters.AddWithValue("$itemId", conflict.ItemId);
        command.Parameters.AddWithValue("$field", conflict.Field);
        command.Parameters.AddWithValue("$detectedAt", detectedAt);
        command.Parameters.AddWithValue("$opAId", conflict.OpAId);
        command.Parameters.AddWithValue("$opAValueJson", opA.ValueJson);
        command.Parameters.AddWithValue("$opALogicalVersion", opA.LogicalVersion);
        command.Parameters.AddWithValue("$opAOriginDeviceId", opA.OriginDeviceId);
        command.Parameters.AddWithValue("$opBId", conflict.OpBId);
        command.Parameters.AddWithValue("$opBValueJson", opB.ValueJson);
        command.Parameters.AddWithValue("$opBLogicalVersion", opB.LogicalVersion);
        command.Parameters.AddWithValue("$opBOriginDeviceId", opB.OriginDeviceId);
        command.Parameters.AddWithValue("$winnerOpId", conflict.WinnerOpId);
        command.Parameters.AddWithValue("$loserOpId", conflict.LoserOpId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string ComputeConflictId(string table, string itemId, string field, string opAId, string opBId)
    {
        var ordered = new[] { opAId, opBId }.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var payload = string.Join("\n", table, itemId, field, ordered[0], ordered[1]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static async Task<StoredOp?> ReadOpPayloadAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredOp(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11));
    }

    private static async Task<StoredConflictIdentity?> ReadConflictIdentityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string conflictId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT tbl, item_id, field,
                   op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
                   op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
                   winner_op_id, loser_op_id
            FROM sync_conflicts WHERE conflict_id=$conflictId
            """;
        command.Parameters.AddWithValue("$conflictId", conflictId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredConflictIdentity(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11),
            reader.GetString(12));
    }

    private sealed record StoredConflictIdentity(
        string Table,
        string ItemId,
        string Field,
        string OpAId,
        string OpAValueJson,
        long OpALogicalVersion,
        string OpAOriginDeviceId,
        string OpBId,
        string OpBValueJson,
        long OpBLogicalVersion,
        string OpBOriginDeviceId,
        string WinnerOpId,
        string LoserOpId);

    private static int CompareTuple((long LogicalVersion, string OriginDeviceId, string OpId) left, (long, string, string) right)
    {
        var version = left.LogicalVersion.CompareTo(right.Item1);
        if (version != 0)
        {
            return version;
        }

        var device = string.CompareOrdinal(left.OriginDeviceId, right.Item2);
        return device != 0 ? device : string.CompareOrdinal(left.OpId, right.Item3);
    }

    private static async Task<string> ReadOpValueAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value_json FROM replication_ops WHERE op_id=$opId";
        command.Parameters.AddWithValue("$opId", opId);
        return Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task<(long LogicalVersion, string OriginDeviceId, string OpId)> ReadOpTupleAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT logical_version, origin_device_id, op_id FROM replication_ops WHERE op_id=$opId";
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.CursorStateCorruption, "有效寄存器引用的操作缺失。");
        }

        return (reader.GetInt64(0), reader.GetString(1), reader.GetString(2));
    }

    private static async Task<bool> OpValueEqualsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        string expected,
        CancellationToken ct)
    {
        var text = await ReadOpValueAsync(connection, transaction, opId, ct);
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.String
                   && string.Equals(document.RootElement.GetString(), expected, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<bool> ChainReachesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string startOpId,
        string targetOpId,
        string table,
        string itemId,
        string field,
        CancellationToken ct)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = startOpId;
        while (!string.IsNullOrEmpty(current))
        {
            if (string.Equals(current, targetOpId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!visited.Add(current))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.OperationIdentityConflict, "祖先链成环。");
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT base_op_id, tbl, item_id, field FROM replication_ops WHERE op_id=$opId";
            command.Parameters.AddWithValue("$opId", current);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return false; // 缺失 base → 并发
            }

            var baseOpId = reader.GetString(0);
            if (!string.Equals(reader.GetString(1), table, StringComparison.Ordinal)
                || !string.Equals(reader.GetString(2), itemId, StringComparison.Ordinal)
                || !string.Equals(reader.GetString(3), field, StringComparison.Ordinal))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.OperationIdentityConflict, "祖先链跨寄存器。");
            }

            current = baseOpId;
        }

        return false;
    }

    private static async Task<bool> StoredIdenticalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation incoming,
        CancellationToken ct)
    {
        var stored = await FindByIdentityAsync(connection, transaction, incoming.OpId, incoming.OriginDeviceId, incoming.OriginSeq, ct);
        if (stored is null)
        {
            return false;
        }

        if (!string.Equals(stored.OpId, incoming.OpId, StringComparison.Ordinal)
            || !string.Equals(stored.OriginDeviceId, incoming.OriginDeviceId, StringComparison.Ordinal)
            || stored.OriginSeq != incoming.OriginSeq
            || !string.Equals(stored.BatchId, incoming.BatchId, StringComparison.Ordinal)
            || !string.Equals(stored.Table, incoming.Table, StringComparison.Ordinal)
            || !string.Equals(stored.ItemId, incoming.ItemId, StringComparison.Ordinal)
            || !string.Equals(stored.Field, incoming.Field, StringComparison.Ordinal)
            || !string.Equals(stored.Kind, incoming.Kind, StringComparison.Ordinal)
            || stored.LogicalVersion != incoming.LogicalVersion
            || !string.Equals(stored.BaseOpId, incoming.BaseOpId, StringComparison.Ordinal)
            || !string.Equals(stored.CreatedAt, incoming.CreatedAt, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.OperationIdentityConflict, "同身份不同载荷。");
        }

        return ValueStructurallyEqual(stored.ValueJson, incoming.Value);
    }

    private static async Task<bool> IdentityCollidesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation incoming,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
              SELECT 1 FROM replication_ops
              WHERE op_id=$opId
                 OR (origin_device_id=$origin AND origin_seq=$originSeq))
            """;
        command.Parameters.AddWithValue("$opId", incoming.OpId);
        command.Parameters.AddWithValue("$origin", incoming.OriginDeviceId);
        command.Parameters.AddWithValue("$originSeq", incoming.OriginSeq);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<StoredOp?> FindByIdentityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        string originDeviceId,
        long originSeq,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops
            WHERE op_id=$opId
               OR (origin_device_id=$origin AND origin_seq=$originSeq)
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$opId", opId);
        command.Parameters.AddWithValue("$origin", originDeviceId);
        command.Parameters.AddWithValue("$originSeq", originSeq);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredOp(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11));
    }

    private static bool ValueStructurallyEqual(string storedJson, JsonElement incoming)
    {
        try
        {
            using var document = JsonDocument.Parse(storedJson);
            return JsonElement.DeepEquals(document.RootElement, incoming);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string RegisterKey(string table, string itemId, string field) =>
        $"{table}\u001f{itemId}\u001f{field}";

    private static async Task InsertOperationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation operation,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO replication_ops(
              op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field,
              kind, value_json, logical_version, base_op_id, created_at)
            VALUES($opId, $originDeviceId, $originSeq, $batchId, $table, $itemId, $field,
              $kind, $valueJson, $logicalVersion, $baseOpId, $createdAt)
            """;
        command.Parameters.AddWithValue("$opId", operation.OpId);
        command.Parameters.AddWithValue("$originDeviceId", operation.OriginDeviceId);
        command.Parameters.AddWithValue("$originSeq", operation.OriginSeq);
        command.Parameters.AddWithValue("$batchId", operation.BatchId);
        command.Parameters.AddWithValue("$table", operation.Table);
        command.Parameters.AddWithValue("$itemId", operation.ItemId);
        command.Parameters.AddWithValue("$field", operation.Field);
        command.Parameters.AddWithValue("$kind", operation.Kind);
        command.Parameters.AddWithValue("$valueJson", operation.Value.GetRawText());
        command.Parameters.AddWithValue("$logicalVersion", operation.LogicalVersion);
        command.Parameters.AddWithValue("$baseOpId", operation.BaseOpId);
        command.Parameters.AddWithValue("$createdAt", operation.CreatedAt);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertFieldVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation operation,
        CancellationToken ct)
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
        command.Parameters.AddWithValue("$table", operation.Table);
        command.Parameters.AddWithValue("$itemId", operation.ItemId);
        command.Parameters.AddWithValue("$field", operation.Field);
        command.Parameters.AddWithValue("$logicalVersion", operation.LogicalVersion);
        command.Parameters.AddWithValue("$originDeviceId", operation.OriginDeviceId);
        command.Parameters.AddWithValue("$opId", operation.OpId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation operation,
        V2OpOutcome outcome,
        string applyTime,
        CancellationToken ct)
    {
        var token = outcome switch
        {
            V2OpOutcome.Applied => "applied",
            V2OpOutcome.RetainedStale => "retained_stale",
            V2OpOutcome.ConflictWinner => "conflict_winner",
            V2OpOutcome.ConflictLoser => "conflict_loser",
            V2OpOutcome.BlockedByDelete => "blocked_deleted",
            _ => "applied",
        };
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'c2c-v2', $table, $itemId, $field, $kind, '', $valueJson, $result, $batchId)
            """;
        command.Parameters.AddWithValue("$at", applyTime);
        command.Parameters.AddWithValue("$table", operation.Table);
        command.Parameters.AddWithValue("$itemId", operation.ItemId);
        command.Parameters.AddWithValue("$field", operation.Field);
        command.Parameters.AddWithValue("$kind", operation.Kind);
        command.Parameters.AddWithValue("$valueJson", operation.Value.GetRawText());
        command.Parameters.AddWithValue("$result", token);
        command.Parameters.AddWithValue("$batchId", operation.BatchId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertCursorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string peerId,
        string generation,
        long cursor,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO replication_peer_cursors(peer_id, endpoint_generation, relay_cursor, last_success_at, protocol_version)
            VALUES($peerId, $generation, $cursor, $at, '2.0')
            ON CONFLICT(peer_id) DO UPDATE SET
              endpoint_generation=excluded.endpoint_generation,
              relay_cursor=excluded.relay_cursor,
              last_success_at=excluded.last_success_at,
              protocol_version=excluded.protocol_version
            """;
        command.Parameters.AddWithValue("$peerId", peerId);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$cursor", cursor);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToOffset(ChinaOffset).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<CursorRow?> ReadCursorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string peerId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT endpoint_generation, relay_cursor, protocol_version FROM replication_peer_cursors WHERE peer_id=$peerId";
        command.Parameters.AddWithValue("$peerId", peerId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new CursorRow(reader.GetString(0), reader.GetInt64(1), reader.GetString(2));
    }

    private static async Task VerifySchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k='schema_version'";
        var version = Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        if (!string.Equals(version, "1.9", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.DomainInvariantViolation, $"数据库 schema 非 1.9（实际 {version ?? "(空)"}）。");
        }

        await using var mode = connection.CreateCommand();
        mode.Transaction = transaction;
        mode.CommandText = "SELECT v FROM meta WHERE k='replication_v2_mode'";
        var modeValue = Convert.ToString(await mode.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        if (!string.Equals(modeValue, "shadow", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.DomainInvariantViolation, "replication_v2_mode 不是 shadow。");
        }
    }

    /// <summary>
    /// CR-034 阶段 D-3a 门：只验证完整 marker batch 的跨 operation 结构（失败 DVI，零写入）。
    /// 不再拒绝无 marker 的普通代际锚 segment，也不拒绝 marker batch 外的普通 progress_nodes batch——
    /// 它们由事务内的代际 barrier（每个非 marker batch 分类前的 resolver 归属检查）逐 op 分类。
    /// 本方法只读内存中的 ValidatedV2Segment，不触碰数据库；必须在任何写门前执行。
    /// </summary>
    private static void ApplyGenerationProtocolSafetyGate(ValidatedV2Segment segment)
    {
        foreach (var batch in segment.Operations.GroupBy(op => op.BatchId, StringComparer.Ordinal))
        {
            if (batch.Any(IsMarker))
            {
                ReplicationV2GenerationBatch.Validate(batch.ToArray());
            }
        }
    }

    private static bool IsMarker(ValidatedV2Operation op) =>
        string.Equals(op.Table, "progress_nodes", StringComparison.Ordinal)
        && string.Equals(op.ItemId, "$plan", StringComparison.Ordinal)
        && string.Equals(op.Field, "$generation", StringComparison.Ordinal)
        && string.Equals(op.Kind, "replace_generation", StringComparison.Ordinal);

    /// <summary>CR-034 阶段 D-3a：代际 barrier 只作用于 progress_nodes 普通 op（marker batch 已单独分流）。</summary>
    private static bool IsProgressNode(ValidatedV2Operation op) =>
        string.Equals(op.Table, "progress_nodes", StringComparison.Ordinal);

    /// <summary>
    /// CR-034 阶段 D-1：段内 batch identity guard（纯内存，codec 校验后、写门前）。
    /// 同一 batch_id 的所有 op 必须共享 (origin_device_id, logical_version, created_at)；
    /// 失败以 OperationIdentityConflict 硬停，零数据库接触。origin_seq 不参与身份。
    /// </summary>
    private static void ValidateSegmentBatchIdentities(ValidatedV2Segment segment)
    {
        foreach (var group in segment.Operations.GroupBy(op => op.BatchId, StringComparer.Ordinal))
        {
            var batchOps = group.ToArray();
            var first = batchOps[0];
            for (var index = 1; index < batchOps.Length; index++)
            {
                var op = batchOps[index];
                if (!string.Equals(op.OriginDeviceId, first.OriginDeviceId, StringComparison.Ordinal)
                    || op.LogicalVersion != first.LogicalVersion
                    || !string.Equals(op.CreatedAt, first.CreatedAt, StringComparison.Ordinal))
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.OperationIdentityConflict,
                        $"段内 batch 身份不一致：batch_id={group.Key}。");
                }
            }
        }
    }

    /// <summary>
    /// CR-034 阶段 D-1：数据库 batch identity guard。事务内、任何 InsertOperationAsync 之前执行。
    /// 对 segment 每个 batch，查询 replication_ops 中该 batch_id 的全部既有 rows，并与传入 batch
    /// 的身份三元组逐行比较；不一致即 OperationIdentityConflict，整段回滚。允许相同身份的
    /// duplicate/relay/restart，不把 origin_seq 纳入身份。
    /// </summary>
    private static async Task ValidateDatabaseBatchIdentitiesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Segment segment,
        CancellationToken ct)
    {
        foreach (var group in segment.Operations.GroupBy(op => op.BatchId, StringComparer.Ordinal))
        {
            var batchOps = group.ToArray();
            var originDeviceId = batchOps[0].OriginDeviceId;
            var logicalVersion = batchOps[0].LogicalVersion;
            var createdAt = batchOps[0].CreatedAt;

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT origin_device_id, logical_version, created_at
                FROM replication_ops WHERE batch_id=$batchId
                """;
            command.Parameters.AddWithValue("$batchId", group.Key);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!string.Equals(reader.GetString(0), originDeviceId, StringComparison.Ordinal)
                    || reader.GetInt64(1) != logicalVersion
                    || !string.Equals(reader.GetString(2), createdAt, StringComparison.Ordinal))
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.OperationIdentityConflict,
                        $"数据库既有 batch 身份不一致：batch_id={group.Key}。");
                }
            }
        }
    }

    private static async Task<string> ReadOpKindAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT kind FROM replication_ops WHERE op_id=$opId";
        command.Parameters.AddWithValue("$opId", opId);
        return Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>
    /// O6：按本 segment 的寄存器键（op 字段 + 实体 $entity + 进度 $generation 标记）查 field_versions，
    /// 不再整表装载。effective 字典只被这些键读取，其余行本就不会被消费。
    /// </summary>
    private static async Task<Dictionary<string, string>> ReadEffectiveRegistersAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Segment segment,
        CancellationToken ct)
    {
        var keys = segment.Operations
            .Where(op => !string.Equals(op.Table, "timeline", StringComparison.Ordinal))
            .Select(op => (Table: op.Table, ItemId: op.ItemId, Field: op.Field))
            .Concat(segment.Operations
                .Where(op => !string.Equals(op.Table, "timeline", StringComparison.Ordinal))
                .Select(op => (Table: op.Table, ItemId: op.ItemId, Field: "$entity")))
            .Append((Table: "progress_nodes", ItemId: "$plan", Field: "$generation"))
            .Distinct()
            .ToArray();

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (keys.Length == 0)
        {
            return result;
        }

        var placeholder = string.Join(", ", keys.Select((_, index) => $"($t{index}, $i{index}, $f{index})"));
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = string.Format(
            CultureInfo.InvariantCulture,
            "SELECT tbl, item_id, field, op_id FROM replication_field_versions WHERE (tbl, item_id, field) IN ({0})",
            placeholder);
        for (var index = 0; index < keys.Length; index++)
        {
            command.Parameters.AddWithValue("$t" + index, keys[index].Table);
            command.Parameters.AddWithValue("$i" + index, keys[index].ItemId);
            command.Parameters.AddWithValue("$f" + index, keys[index].Field);
        }

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result[RegisterKey(reader.GetString(0), reader.GetString(1), reader.GetString(2))] = reader.GetString(3);
        }

        return result;
    }

    private sealed record StoredOp(
        string OpId,
        string OriginDeviceId,
        long OriginSeq,
        string BatchId,
        string Table,
        string ItemId,
        string Field,
        string Kind,
        string ValueJson,
        long LogicalVersion,
        string BaseOpId,
        string CreatedAt);

    private sealed record CursorRow(string EndpointGeneration, long RelayCursor, string ProtocolVersion);
}

/// <summary>
/// CR-034 阶段 D-1：普通 progress_nodes operation 的代际归属解析与当前代际读取。
/// 只读 replication_ops 原始表，绝不读业务 progress_nodes.plan_generation_id。
/// 冻结算法（任务单 §5）：self-anchor → 同批 sibling 锚 → base_op_id 链回溯（首个锚即归属）；
/// 空 base/缺失祖先 → unknown（null）；cycle/cross-register/多锚/非法锚/批身份不一致 → OperationIdentityConflict。
/// </summary>
internal static class SqliteReplicationV2GenerationResolver
{
    private static readonly Regex GenerationIdPattern = new(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 解析单个非 marker operation 的归属代际。调用方须先确保该 operation 已落入 replication_ops
    /// （或以相同身份存在于其 batch 内）；本方法不写任何行。
    /// </summary>
    public static async Task<string?> ResolveOperationGenerationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ValidatedV2Operation operation,
        CancellationToken ct)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var register = (operation.Table, operation.ItemId, operation.Field);
        var currentId = operation.OpId;
        var currentBatchId = operation.BatchId;
        var currentTriple = (operation.OriginDeviceId, operation.LogicalVersion, operation.CreatedAt);
        var currentBaseOpId = operation.BaseOpId;
        var isSelfAnchor = IsGenerationAnchor(operation);

        while (true)
        {
            if (!visited.Add(currentId))
            {
                throw Conflict($"祖先链成环，无法解析 operation_generation：{currentId}");
            }

            // 该 batch 的既有 ops 必须与被追溯 op 共享身份三元组。
            var batchOps = await ReadBatchOpsAsync(connection, transaction, currentBatchId, ct);
            foreach (var op in batchOps)
            {
                if (!string.Equals(op.OriginDeviceId, currentTriple.OriginDeviceId, StringComparison.Ordinal)
                    || op.LogicalVersion != currentTriple.LogicalVersion
                    || !string.Equals(op.CreatedAt, currentTriple.CreatedAt, StringComparison.Ordinal))
                {
                    throw Conflict($"batch 身份不一致，无法解析 operation_generation：batch_id={currentBatchId}。");
                }
            }

            var anchors = batchOps.Where(op =>
                    string.Equals(op.ItemId, register.ItemId, StringComparison.Ordinal)
                    && string.Equals(op.Field, "plan_generation_id", StringComparison.Ordinal)
                    && string.Equals(op.Kind, "set", StringComparison.Ordinal))
                .ToArray();
            if (anchors.Length > 1
                || (isSelfAnchor && anchors.Length == 1 && !string.Equals(anchors[0].OpId, currentId, StringComparison.Ordinal)))
            {
                throw Conflict($"同 batch {currentBatchId} 内节点 {register.ItemId} 出现多个 generation 锚。");
            }

            if (isSelfAnchor)
            {
                return ParseGenerationValue(operation.Value, currentId);
            }

            if (anchors.Length == 1)
            {
                return ParseStoredGeneration(anchors[0]);
            }

            if (string.IsNullOrEmpty(currentBaseOpId))
            {
                return null;
            }

            var ancestor = await ReadOpAsync(connection, transaction, currentBaseOpId, ct);
            if (ancestor is null)
            {
                return null; // 缺失祖先 → legacy/unknown。
            }

            if (!string.Equals(ancestor.Table, register.Table, StringComparison.Ordinal)
                || !string.Equals(ancestor.ItemId, register.ItemId, StringComparison.Ordinal)
                || !string.Equals(ancestor.Field, register.Field, StringComparison.Ordinal))
            {
                throw Conflict($"祖先链跨寄存器：{currentBaseOpId}");
            }

            currentId = ancestor.OpId;
            currentBatchId = ancestor.BatchId;
            currentTriple = (ancestor.OriginDeviceId, ancestor.LogicalVersion, ancestor.CreatedAt);
            currentBaseOpId = ancestor.BaseOpId;
            isSelfAnchor = false;
        }
    }

    /// <summary>
    /// 读取当前代际：只从 replication_field_versions('progress_nodes','$plan','$generation')
    /// 指向的 marker 原始 op 读 value_json.plan_generation_id。无 FV → null；缺 op / 错误
    /// tuple/kind / 非法 payload → OperationIdentityConflict。
    /// </summary>
    public static async Task<string?> ReadCurrentGenerationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT fv.op_id, o.tbl, o.item_id, o.field, o.kind, o.value_json
            FROM replication_field_versions fv
            LEFT JOIN replication_ops o ON o.op_id = fv.op_id
            WHERE fv.tbl='progress_nodes' AND fv.item_id='$plan' AND fv.field='$generation'
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var opId = reader.GetString(0);
        if (reader.IsDBNull(1))
        {
            throw Conflict($"当前代际 field version 指向缺失操作：{opId}");
        }

        if (!string.Equals(reader.GetString(1), "progress_nodes", StringComparison.Ordinal)
            || !string.Equals(reader.GetString(2), "$plan", StringComparison.Ordinal)
            || !string.Equals(reader.GetString(3), "$generation", StringComparison.Ordinal)
            || !string.Equals(reader.GetString(4), "replace_generation", StringComparison.Ordinal))
        {
            throw Conflict($"当前代际 field version 指向非法操作：{opId}");
        }

        return ParseMarkerGeneration(reader.GetString(5), opId);
    }

    private static bool IsGenerationAnchor(ValidatedV2Operation operation) =>
        string.Equals(operation.Field, "plan_generation_id", StringComparison.Ordinal)
        && string.Equals(operation.Kind, "set", StringComparison.Ordinal);

    private static string ParseGenerationValue(JsonElement value, string context)
    {
        if (value.ValueKind != JsonValueKind.String || !GenerationIdPattern.IsMatch(value.GetString()!))
        {
            throw Conflict($"generation 锚值非法：{context}");
        }

        return value.GetString()!;
    }

    private static string ParseStoredGeneration(StoredGenerationOp anchor)
    {
        try
        {
            using var document = JsonDocument.Parse(anchor.ValueJson);
            return ParseGenerationValue(document.RootElement, anchor.OpId);
        }
        catch (JsonException)
        {
            throw Conflict($"generation 锚值非法：{anchor.OpId}");
        }
    }

    /// <summary>
    /// 解析当前代际 marker payload。复用 codec 的冻结 marker 校验（设计 38 §2.3：恰有
    /// plan_generation_id 与 node_ids 两个大小写精确属性、generation 32 位小写 hex、
    /// node_ids 字符串数组非空/非 $/UTF-8 ≤ 128/不重复），不另设更弱规则。
    /// codec 校验抛 UnsupportedOperation → 本边界稳定映射为 OperationIdentityConflict。
    /// </summary>
    private static string ParseMarkerGeneration(string valueJson, string opId)
    {
        try
        {
            using var document = JsonDocument.Parse(valueJson);
            ReplicationV2SegmentCodec.ValidateOperationTuple(
                "progress_nodes", "$plan", "$generation", "replace_generation", document.RootElement);
            return document.RootElement.GetProperty("plan_generation_id").GetString()!;
        }
        catch (ReplicationV2ApplyException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Conflict($"当前代际 marker 载荷不合法：{opId}");
        }
    }

    private static async Task<IReadOnlyList<StoredGenerationOp>> ReadBatchOpsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string batchId,
        CancellationToken ct)
    {
        var result = new List<StoredGenerationOp>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, batch_id, logical_version, created_at,
                   tbl, item_id, field, kind, base_op_id, value_json
            FROM replication_ops WHERE batch_id=$batchId
            """;
        command.Parameters.AddWithValue("$batchId", batchId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new StoredGenerationOp(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10)));
        }

        return result;
    }

    private static async Task<StoredGenerationOp?> ReadOpAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string opId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, batch_id, logical_version, created_at,
                   tbl, item_id, field, kind, base_op_id, value_json
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredGenerationOp(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10));
    }

    private static ReplicationV2ApplyException Conflict(string message) =>
        new(ReplicationV2ApplyErrorCode.OperationIdentityConflict, message);

    private sealed record StoredGenerationOp(
        string OpId,
        string OriginDeviceId,
        string BatchId,
        long LogicalVersion,
        string CreatedAt,
        string Table,
        string ItemId,
        string Field,
        string Kind,
        string BaseOpId,
        string ValueJson);
}
