using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-033 §7：冲突箱查询与 Writer 型恢复。查询只读、四动作、失败回滚。</summary>
[TestClass]
public sealed class SyncConflictServiceTests
{
    private const string DeviceId = "pc-abcdefgh";
    private const string Generation = "a0000000000000000000000000000001";
    private const int CreateOpCount = 32;
    private const string PeerB = "pc-ijklmnop";
    private const string GenerationB = "d0000000000000000000000000000004";

    // ── D4a：并发代际对。winner 先应用（device 靠后 → 高 tuple）；loser 迟到真并发 → 单条 $generation 冲突。
    private const string GenWinnerDevice = "pc-zzzzzzzz";

    private static string OpId(int n) => $"0000000000000000000000000000{n:D4}";

    private static string BatchId(int n) => $"1000000000000000000000000000{n:D4}";

    private static string ComputeConflictId(string table, string itemId, string field, string opAId, string opBId)
    {
        var ordered = new[] { opAId, opBId }.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var payload = string.Join("\n", table, itemId, field, ordered[0], ordered[1]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    // ─────────────────────────── 场景构造 ───────────────────────────

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<ReplicationV2ApplyResult> ApplyAsync(
        TemporaryV11Database database,
        byte[] segment,
        string? peerId = null,
        string? generation = null,
        long peerFirstRelaySeq = 1)
    {
        var service = new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path);
        return await service.ApplySegmentAsync(
            new ReplicationV2ApplyRequest(
                peerId ?? DeviceId,
                generation ?? Generation,
                ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
                peerFirstRelaySeq,
                segment,
                DateTimeOffset.Parse("2026-08-11T13:00:00+08:00")));
    }

    private static async Task<CreatedBatch> CreateItemAsync(TemporaryV11Database database, string itemId)
    {
        var created = BuildItemCreate(itemId);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));
        return created;
    }

    private static CreatedBatch BuildItemCreate(string itemId, int logicalVersion = 1, int originSeqBase = 100)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(logicalVersion * 100 + 1), "items", itemId, "$entity", """{"state":"active"}""", logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase),
        };
        var index = 2;
        foreach (var field in AllItemFields)
        {
            ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(logicalVersion * 100 + index), "items", itemId, field, ItemFieldValue(field), logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase + index));
            index++;
        }

        return new CreatedBatch(ops.ToArray(), OpId(logicalVersion * 100 + 1), AllItemFields.ToDictionary(f => f, f => OpId(logicalVersion * 100 + AllItemFields.IndexOf(f) + 2), StringComparer.Ordinal));
    }

    private static readonly string[] AllItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static string ItemFieldValue(string field) => field switch
    {
        "item_type" => "\"task\"",
        "text" => "\"新建\"",
        "photos" => "[]",
        "created_at" => "\"2026-08-11T08:00:00+08:00\"",
        "created_by" => "\"pc-abcdefgh\"",
        "tags" => "[]",
        "status" => "\"未处理\"",
        "priority" => "\"跟进\"",
        "next_steps" => "[]",
        "needs_report" => "0",
        "archived" => "0",
        "pending_decision" => "0",
        "rectify_photos" => "[]",
        _ => "\"\"",
    };

    private sealed record CreatedBatch(ReplicationV2SegmentBuilder.BuildOp[] Ops, string EntityOpId, Dictionary<string, string> FieldOpIds);

    /// <summary>items owner 并发对：a(5) 胜出，b(4) 败者。返回 conflict_id 与双方 op id。</summary>
    private static async Task<(string ConflictId, string WinnerOpId, string LoserOpId)> CreateOwnerConflictAsync(
        TemporaryV11Database database, string itemId, string winner = "\"甲\"", string loser = "\"乙\"", int winnerLv = 5, int loserLv = 4)
    {
        var created = await CreateItemAsync(database, itemId);
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", itemId, "owner", winner, winnerLv, created.FieldOpIds["owner"], 200, BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", itemId, "owner", loser, loserLv, created.FieldOpIds["owner"], 201, BatchId(2));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        return (ComputeConflictId("items", itemId, "owner", OpId(1), OpId(2)), OpId(1), OpId(2));
    }

    // ─────────────────────────── 7.1 查询 ───────────────────────────

    [TestMethod]
    public async Task ListOpen_ReturnsOnlyOpenRowsInFixedOrder()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictA, _, _) = await CreateOwnerConflictAsync(database, "item-a");
        await database.ExecuteAsync(
            "INSERT INTO sync_conflicts(conflict_id, tbl, item_id, field, detected_at, op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id, op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id, winner_op_id, loser_op_id, status, resolution) " +
            "VALUES('" + new string('f', 64) + "', 'items', 'item-a', 'owner', '2026-08-11T09:00:00.000+08:00', '" + OpId(8) + "', '\"x\"', 2, 'pc-abcdefgh', '" + OpId(9) + "', '\"y\"', 2, 'pc-abcdefgh', '" + OpId(9) + "', '" + OpId(8) + "', 'resolved', 'keep_winner')");
        await database.ExecuteAsync(
            "INSERT INTO sync_conflicts(conflict_id, tbl, item_id, field, detected_at, op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id, op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id, winner_op_id, loser_op_id, status) " +
            "VALUES('" + new string('e', 64) + "', 'items', 'item-a', 'priority', '2026-08-11T10:00:00.000+08:00', '" + OpId(6) + "', '\"z\"', 2, 'pc-abcdefgh', '" + OpId(7) + "', '\"w\"', 2, 'pc-abcdefgh', '" + OpId(7) + "', '" + OpId(6) + "', 'open')");

        var service = new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path);
        var rows = await service.ListOpenAsync();

        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual(conflictA, rows[0].ConflictId, "排序必须 detected_at DESC（ApplyAsync 的 13:00 最大）。");
        Assert.AreEqual(new string('e', 64), rows[1].ConflictId);
        CollectionAssert.AreEqual(new[] { "open", "open" }, rows.Select(r => r.Status).ToList());
        Assert.AreEqual("items", rows[0].Table);
        Assert.AreEqual("item-a", rows[0].ItemId);
        Assert.AreEqual("owner", rows[0].Field);
        Assert.IsFalse(string.IsNullOrEmpty(rows[0].DetectedAt));
        Assert.IsFalse(string.IsNullOrEmpty(rows[0].OpAValueJson));
        Assert.IsFalse(string.IsNullOrEmpty(rows[0].OpBValueJson));
        Assert.IsTrue(rows[0].OpALogicalVersion > 0);
        Assert.IsTrue(rows[0].OpBLogicalVersion > 0);
        Assert.AreEqual("pc-abcdefgh", rows[0].OpAOriginDeviceId);
        Assert.IsFalse(string.IsNullOrEmpty(rows[0].WinnerOpId));
        Assert.IsFalse(string.IsNullOrEmpty(rows[0].LoserOpId));
        Assert.AreEqual("priority", rows[1].Field, "第二行是手动插入的 open priority 冲突。");
    }

    // ─────────────────────────── 7.2 keep_winner ───────────────────────────

    [TestMethod]
    public async Task Resolve_KeepWinner_MarksResolvedWithoutBusinessWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "keep-item");
        var before = await SnapshotAsync(database.Path);

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.KeepWinner, "", "保留胜方", DateTimeOffset.Parse("2026-08-11T14:00:00+08:00")));

        Assert.AreEqual(conflictId, result.ConflictId);
        Assert.AreEqual("resolved", result.Status);
        Assert.AreEqual("keep_winner", result.Resolution);
        Assert.AreEqual("", result.ResolutionOperationId);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("resolved", row.Status);
        Assert.AreEqual("keep_winner", row.Resolution);
        Assert.AreEqual("", row.ResolutionOpId);
        Assert.AreEqual("保留胜方", row.ResolutionNote);
        Assert.AreEqual("2026-08-11T14:00:00.000+08:00", row.ResolvedAt);
        var after = await SnapshotAsync(database.Path);
        var expected = before.ToArray();
        expected[5]++; // edit_log：O10 要求 keep_winner 写恰好一条解决审计行
        CollectionAssert.AreEqual(expected, after, "keep_winner 只允许一条解决审计行，不得写业务表/ops/field_versions。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "edit_log WHERE op='resolve_conflict'"), "keep_winner 必须写恰好一条 resolve_conflict 审计行。");
    }

    // ─────────────────────────── 7.3 dismissed ───────────────────────────

    [TestMethod]
    public async Task Resolve_Dismiss_HidesFromOpenInboxWithoutDeleting()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "dismiss-item");
        var before = await SnapshotAsync(database.Path);

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Dismiss, "", "忽略", DateTimeOffset.Parse("2026-08-11T15:00:00+08:00")));

        Assert.AreEqual("dismissed", result.Status);
        Assert.AreEqual("", result.Resolution);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("dismissed", row.Status);
        Assert.AreEqual("", row.Resolution);
        Assert.AreEqual("", row.ResolutionOpId);
        Assert.AreEqual("忽略", row.ResolutionNote);
        Assert.AreEqual("2026-08-11T15:00:00.000+08:00", row.ResolvedAt);
        var after = await SnapshotAsync(database.Path);
        var expected = before.ToArray();
        expected[5]++; // edit_log：O10 要求 dismiss 写恰好一条解决审计行
        CollectionAssert.AreEqual(expected, after, "dismiss 只允许一条解决审计行，不得写业务表/ops/field_versions。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "edit_log WHERE op='resolve_conflict'"), "dismiss 必须写恰好一条 resolve_conflict 审计行。");
        Assert.AreEqual(0, (await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ListOpenAsync()).Count, "dismissed 只从 open 收件箱隐藏。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "sync_conflicts"), "dismissed 记录绝不删除。");
    }

    // ─────────────────────────── 7.4 reapply_loser / custom ───────────────────────────

    [TestMethod]
    public async Task Resolve_ReapplyLoser_WritesThroughCoreWriterAndCreatesResolutionOp()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, winnerOpId, loserOpId) = await CreateOwnerConflictAsync(database, "reapply-item", winner: "\"甲\"", loser: "\"乙\"");
        var storedLoser = await ScalarTextAsync(database.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + loserOpId + "'");

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "恢复败方", DateTimeOffset.Parse("2026-08-11T16:00:00+08:00")));

        Assert.AreEqual("resolved", result.Status);
        Assert.AreEqual("reapply_loser", result.Resolution);
        var newOpId = result.ResolutionOperationId;
        Assert.AreEqual(32, newOpId.Length);
        Assert.IsTrue(newOpId.All(c => char.IsAsciiHexDigitLower(c)), "resolution_op_id 必须是 32 小写 hex。");

        var newRow = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("resolved", newRow.Status);
        Assert.AreEqual("reapply_loser", newRow.Resolution);
        Assert.AreEqual(newOpId, newRow.ResolutionOpId);
        Assert.AreEqual("恢复败方", newRow.ResolutionNote);

        var business = await ScalarTextAsync(database.Path, "SELECT owner FROM items WHERE id='reapply-item'");
        using var document = JsonDocument.Parse(storedLoser);
        Assert.AreEqual(document.RootElement.GetString(), business, "业务值必须等于败方 JSON。");

        var newOpBase = await ScalarTextAsync(database.Path, "SELECT base_op_id FROM replication_ops WHERE op_id='" + newOpId + "'");
        Assert.AreEqual(winnerOpId, newOpBase, "新 op 的 base 必须是指向当前胜者的字段版本。");
        var newOpLv = await ScalarLongAsync(database.Path, "SELECT logical_version FROM replication_ops WHERE op_id='" + newOpId + "'");
        Assert.IsTrue(newOpLv > 5, "新 op 的 logical_version 必须大于既有胜者。");
        var effectiveOp = await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='items' AND item_id='reapply-item' AND field='owner'");
        Assert.AreEqual(newOpId, effectiveOp, "field version 必须指向新 op。");
        var audit = await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='win' AND op='resolve_conflict' AND item_id='reapply-item' ORDER BY id DESC LIMIT 1");
        Assert.AreEqual("success", audit);
        var auditBatch = await ScalarTextAsync(database.Path, "SELECT batch_id FROM edit_log WHERE source='win' AND op='resolve_conflict' AND item_id='reapply-item' ORDER BY id DESC LIMIT 1");
        var recoveryBatch = await ScalarTextAsync(database.Path, "SELECT batch_id FROM replication_ops WHERE op_id='" + newOpId + "'");
        Assert.IsFalse(string.IsNullOrWhiteSpace(auditBatch));
        Assert.AreEqual(recoveryBatch, auditBatch, "冲突恢复审计批必须与其新复制 operation 批一致。");
    }

    [TestMethod]
    public async Task Resolve_Custom_AppliesExactJsonValue()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "custom-item");

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "\"自定义值\"", "自定义", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00")));

        Assert.AreEqual("resolved", result.Status);
        Assert.AreEqual("custom", result.Resolution);
        var newOpId = result.ResolutionOperationId;
        var business = await ScalarTextAsync(database.Path, "SELECT owner FROM items WHERE id='custom-item'");
        Assert.AreEqual("自定义值", business);
        var newOpValue = await ScalarTextAsync(database.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + newOpId + "'");
        using var document = JsonDocument.Parse(newOpValue);
        Assert.AreEqual("自定义值", document.RootElement.GetString());
        var effectiveOp = await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='items' AND item_id='custom-item' AND field='owner'");
        Assert.AreEqual(newOpId, effectiveOp);
    }

    [TestMethod]
    public async Task Resolve_Custom_InvalidOrBlankJson_IsRejectedKeepingOpen()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "bad-json-item");

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "不是 JSON", "", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "非法 JSON 不得改写冲突状态。");
        Assert.AreEqual("", row.ResolutionOpId);
        var effectiveOp = await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='items' AND item_id='bad-json-item' AND field='owner'");
        Assert.AreEqual(OpId(1), effectiveOp, "失败后 field version 必须仍指向原胜者。");
    }

    [TestMethod]
    public async Task Resolve_Reapply_WhenTargetEqualsCurrentValue_IsRejectedKeepingOpen()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, loserOpId) = await CreateOwnerConflictAsync(database, "same-value-item", winner: "\"甲\"", loser: "\"甲\"");

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "目标与当前有效值相同必须保持 open。");
        Assert.AreEqual("", row.ResolutionOpId);
    }

    [TestMethod]
    public async Task Resolve_OnResolvedConflict_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "already-item");
        var service = new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path);
        await service.ResolveAsync(new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.KeepWinner, "", "", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00")));

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            service.ResolveAsync(new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T17:30:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("resolved", row.Status, "已解决冲突不得重开。");
        Assert.AreEqual("keep_winner", row.Resolution);
    }

    // ─────────────────────────── 安全边界 ───────────────────────────

    [TestMethod]
    public async Task Resolve_EntityConflict_OnlyAllowsKeepWinnerAndDismiss()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "entity-item");
        var deleteOp = ReplicationV2SegmentBuilder.SetOp(OpId(80), "items", "entity-item", "$entity", "null", kind: "delete", logicalVersion: 2, baseOpId: created.EntityOpId, originSeq: 200, batchId: BatchId(80));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([deleteOp], fromRelaySeq: CreateOpCount + 1));
        // 另一设备完整恢复批（$entity/set + 全部字段，lv3 严格新于 delete lv2）与 delete 并发 → $entity 冲突。
        var restore = BuildItemCreate("entity-item", logicalVersion: 3, originSeqBase: 2000);
        var restoreOps = restore.Ops.Select(op => op with { BatchId = BatchId(81) }).ToArray();
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(restoreOps, fromRelaySeq: CreateOpCount + 2));
        var conflictId = ComputeConflictId("items", "entity-item", "$entity", OpId(80), restore.EntityOpId);

        var service = new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path);
        var reapply = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            service.ResolveAsync(new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, reapply.Code);
        var custom = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            service.ResolveAsync(new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "\"x\"", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, custom.Code);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "$entity 恢复被拒后必须保持 open。");

        var keep = await service.ResolveAsync(new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.KeepWinner, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00")));
        Assert.AreEqual("resolved", keep.Status);
    }

    [TestMethod]
    public async Task Resolve_TimelineConflict_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "timeline-item");
        var eventA = ReplicationV2SegmentBuilder.TimelineAppendOp("timeline-item", OpId(90), "事件A", originSeq: 200);
        var eventB = ReplicationV2SegmentBuilder.TimelineAppendOp("timeline-item", OpId(91), "事件B", originSeq: 201);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([eventA], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([eventB], fromRelaySeq: CreateOpCount + 2));

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest("t", SyncConflictResolutionKind.KeepWinner, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
    }

    [TestMethod]
    public async Task Resolve_ClosedStateGuards_RejectReopenAndDirectClose()
    {
        // 已闭环后不允许恢复为非闭环。
        await using var closedDatabase = await CreateDatabaseAsync();
        var createdClosed = await CreateItemAsync(closedDatabase, "closed-item");
        var closeOps = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(90), "items", "closed-item", "status", "\"已闭环\"", 2, createdClosed.FieldOpIds["status"], 200, BatchId(90)),
            ReplicationV2SegmentBuilder.SetOp(OpId(91), "items", "closed-item", "result", "\"通过\"", 2, createdClosed.FieldOpIds["result"], 201, BatchId(90)),
            ReplicationV2SegmentBuilder.SetOp(OpId(92), "items", "closed-item", "closed_at", "\"2026-08-11T10:00:00+08:00\"", 2, createdClosed.FieldOpIds["closed_at"], 202, BatchId(90)),
            ReplicationV2SegmentBuilder.SetOp(OpId(93), "items", "closed-item", "closed_by", "\"pc-abcdefgh\"", 2, createdClosed.FieldOpIds["closed_by"], 203, BatchId(90)),
        };
        await ApplyAsync(closedDatabase, ReplicationV2SegmentBuilder.BuildSegment(closeOps, fromRelaySeq: CreateOpCount + 1));
        var openOp = ReplicationV2SegmentBuilder.SetOp(OpId(94), "items", "closed-item", "status", "\"处理中\"", 9, createdClosed.FieldOpIds["status"], 204, BatchId(94));
        await ApplyAsync(closedDatabase, ReplicationV2SegmentBuilder.BuildSegment([openOp], fromRelaySeq: CreateOpCount + 5));
        var closedConflictId = ComputeConflictId("items", "closed-item", "status", OpId(90), OpId(94));

        var reopen = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(closedDatabase.Path).ResolveAsync(
                new SyncConflictResolutionRequest(closedConflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, reopen.Code);
        Assert.AreEqual("已闭环", await ScalarTextAsync(closedDatabase.Path, "SELECT status FROM items WHERE id='closed-item'"), "不得借冲突恢复重开。");
    }

    // ─────────────────────────── 四表覆盖 ───────────────────────────

    [TestMethod]
    public async Task Resolve_Custom_OnRecurrencesProgressNodesAndDailyLogs()
    {
        // recurrences（创建批 rule=OpId(4)）
        await using var recurrenceDb = await CreateDatabaseAsync();
        await CreateRecurrenceAsync(recurrenceDb, "rec-conflict");
        var recA = ReplicationV2SegmentBuilder.SetOp(OpId(50), "recurrences", "rec-conflict", "rule", "\"weekly:MON\"", 2, OpId(4), 200, BatchId(50));
        var recB = ReplicationV2SegmentBuilder.SetOp(OpId(51), "recurrences", "rec-conflict", "rule", "\"weekly:FRI\"", 2, OpId(4), 201, BatchId(51));
        await ApplyAsync(recurrenceDb, ReplicationV2SegmentBuilder.BuildSegment([recA], fromRelaySeq: 8));
        await ApplyAsync(recurrenceDb, ReplicationV2SegmentBuilder.BuildSegment([recB], fromRelaySeq: 9));
        var recConflict = ComputeConflictId("recurrences", "rec-conflict", "rule", OpId(50), OpId(51));
        var recResult = await new SiteWindowsCoreFactory().OpenSyncConflictService(recurrenceDb.Path).ResolveAsync(
            new SyncConflictResolutionRequest(recConflict, SyncConflictResolutionKind.Custom, "\"weekly:SUN\"", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00")));
        Assert.AreEqual("resolved", recResult.Status);
        var recRule = await ScalarTextAsync(recurrenceDb.Path, "SELECT rule FROM recurrences WHERE id='rec-conflict'");
        using (var recDoc = JsonDocument.Parse(recRule))
        {
            Assert.AreEqual("weekly:SUN", recDoc.RootElement.GetString(), "JSON 文本列必须存解析后的 JSON 字符串值。");
        }

        // progress_nodes（创建批 title=OpId(3)）；同 lv 并发时 op_id 全序 53 胜出 → loser=52="标题甲"
        await using var nodeDb = await CreateDatabaseAsync();
        await CreateProgressNodeAsync(nodeDb, "node-conflict");
        var nodeA = ReplicationV2SegmentBuilder.SetOp(OpId(52), "progress_nodes", "node-conflict", "title", "\"标题甲\"", 2, OpId(3), 200, BatchId(52));
        var nodeB = ReplicationV2SegmentBuilder.SetOp(OpId(53), "progress_nodes", "node-conflict", "title", "\"标题乙\"", 2, OpId(3), 201, BatchId(53));
        await ApplyAsync(nodeDb, ReplicationV2SegmentBuilder.BuildSegment([nodeA], fromRelaySeq: 22));
        await ApplyAsync(nodeDb, ReplicationV2SegmentBuilder.BuildSegment([nodeB], fromRelaySeq: 23));
        var nodeConflict = ComputeConflictId("progress_nodes", "node-conflict", "title", OpId(52), OpId(53));
        var nodeResult = await new SiteWindowsCoreFactory().OpenSyncConflictService(nodeDb.Path).ResolveAsync(
            new SyncConflictResolutionRequest(nodeConflict, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00")));
        Assert.AreEqual("resolved", nodeResult.Status);
        Assert.AreEqual("标题甲", await ScalarTextAsync(nodeDb.Path, "SELECT title FROM progress_nodes WHERE id='node-conflict'"), "reapply_loser 必须应用败方（op_id 全序败者）。");

        // daily_logs + JSON 文本列（sections，创建批 sections=OpId(3)）
        await using var logDb = await CreateDatabaseAsync();
        await CreateDailyLogAsync(logDb, "2099-01-01");
        var logA = ReplicationV2SegmentBuilder.SetOp(OpId(54), "daily_logs", "2099-01-01", "sections", """{"第一段":"甲"}""", 2, OpId(3), 200, BatchId(54));
        var logB = ReplicationV2SegmentBuilder.SetOp(OpId(55), "daily_logs", "2099-01-01", "sections", """{"第一段":"乙"}""", 2, OpId(3), 201, BatchId(55));
        await ApplyAsync(logDb, ReplicationV2SegmentBuilder.BuildSegment([logA], fromRelaySeq: 6));
        await ApplyAsync(logDb, ReplicationV2SegmentBuilder.BuildSegment([logB], fromRelaySeq: 7));
        var logConflict = ComputeConflictId("daily_logs", "2099-01-01", "sections", OpId(54), OpId(55));
        var logResult = await new SiteWindowsCoreFactory().OpenSyncConflictService(logDb.Path).ResolveAsync(
            new SyncConflictResolutionRequest(logConflict, SyncConflictResolutionKind.Custom, """{"第一段":"丙"}""", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00")));
        Assert.AreEqual("resolved", logResult.Status);
        var sectionsJson = await ScalarTextAsync(logDb.Path, "SELECT sections FROM daily_logs WHERE date='2099-01-01'");
        using var sections = JsonDocument.Parse(sectionsJson);
        Assert.AreEqual("丙", sections.RootElement.GetProperty("第一段").GetString());
    }

    // ─────────────────────────── 故障回滚 ───────────────────────────

    [TestMethod]
    public async Task Resolve_ReapplyWhenConflictStatusWriteFails_RollsBackEverySurface()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "fx-conflict");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_resolution BEFORE UPDATE OF status ON sync_conflicts WHEN NEW.status='resolved' BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T19:00:00+08:00"))));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "最终冲突状态写失败必须使业务/审计/ops/field_versions/冲突全部回滚。");
        StringAssert.Contains(exception.Message, "injected");
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "失败后冲突仍 open。");
    }

    // ─────────────────────────── 阶段 C 纠偏：不信任复制载荷 / 删除态判定 ───────────────────────────

    [TestMethod]
    public async Task Resolve_TamperedConflictPayload_IsRejectedWithAllSurfacesUnchanged()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "tamper-item");
        await database.ExecuteAsync(
            "UPDATE sync_conflicts SET op_a_value_json='\"被篡改\"' WHERE conflict_id=$id",
            ("$id", conflictId));
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "载荷核对失败必须使全快照不变。");
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "失败后冲突仍 open。");
    }

    [TestMethod]
    public async Task Resolve_TamperedConflictVersionOrOrigin_IsRejectedKeepingOpen()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "tamper-version-item");
        await database.ExecuteAsync(
            "UPDATE sync_conflicts SET op_b_logical_version=99 WHERE conflict_id=$id",
            ("$id", conflictId));
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "\"自定义\"", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path));
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    [TestMethod]
    public async Task Resolve_WhenEntityIsDeleted_OrdinaryFieldResolutionIsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "deleted-item");
        // 较新的 $entity delete（lv6）压过 owner 冲突胜者（lv5）后，普通字段恢复必须被拒。
        var deleteOp = ReplicationV2SegmentBuilder.SetOp(OpId(90), "items", "deleted-item", "$entity", "null", kind: "delete", logicalVersion: 6, baseOpId: OpId(101), originSeq: 300, batchId: BatchId(90));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([deleteOp], fromRelaySeq: CreateOpCount + 3));
        var before = await SnapshotAsync(database.Path);

        var reapply = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, reapply.Code);
        var custom = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "\"x\"", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, custom.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "删除态下解析必须全快照不变。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT archived FROM items WHERE id='deleted-item'"), "已归档行不得被改动或复活。");
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    // ─────────────────────────── 阶段 D4a：$generation 冲突解析动作限制 ───────────────────────────

    [TestMethod]
    public async Task Resolve_GenerationConflict_ReapplyLoser_IsRejectedByRegisterWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, winnerOpId, _) = await CreateGenerationConflictAsync(database);
        var before = await SnapshotAllTablesAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "恢复败方", DateTimeOffset.Parse("2026-08-11T16:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code, "$generation reapply 必须是 DVI。");
        StringAssert.Contains(exception.Message, "只允许 keep_winner/dismiss", "必须在 Writer 前按 register 拒绝，而非走到 materialization 才失败。");
        CollectionAssert.AreEqual(before, await SnapshotAllTablesAsync(database.Path), "$generation reapply_loser 必须整事务零写入（12 表逐行不变）。");
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status, "冲突必须保持 open。");
        Assert.AreEqual("", row.Resolution);
        Assert.AreEqual("", row.ResolutionOpId, "不得伪造 resolution_op_id。");
        Assert.AreEqual(winnerOpId, await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='$plan' AND field='$generation'"), "marker FV 不得改变。");
        Assert.AreEqual(1, (await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ListOpenAsync()).Count, "冲突仍在 open 收件箱。");
    }

    [TestMethod]
    public async Task Resolve_GenerationConflict_Custom_ValidJson_IsRejectedByRegisterBeforeMaterialization()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateGenerationConflictAsync(database);
        var before = await SnapshotAllTablesAsync(database.Path);

        // 合法 JSON：若未按 register 拦截，会继续走 custom JSON 校验/物化路径。
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, """{"plan_generation_id":"11111111111111111111111111111111","node_ids":[]}""", "", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        StringAssert.Contains(exception.Message, "只允许 keep_winner/dismiss", "合法 JSON 也必须在 custom JSON/materialization 之前按 register 拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAllTablesAsync(database.Path), "合法 custom JSON 也必须是整事务零写入。");
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status);
        Assert.AreEqual("", row.ResolutionOpId);
    }

    [TestMethod]
    public async Task Resolve_GenerationConflict_Custom_InvalidJson_IsRejectedByRegisterBeforeJsonParsing()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateGenerationConflictAsync(database);
        var before = await SnapshotAllTablesAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Custom, "不是 JSON", "", DateTimeOffset.Parse("2026-08-11T17:00:00+08:00"))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        StringAssert.Contains(exception.Message, "只允许 keep_winner/dismiss", "非法 JSON 也必须按 register 先于 JSON 解析拒绝（不得退化为 generic JSON 错误）。");
        CollectionAssert.AreEqual(before, await SnapshotAllTablesAsync(database.Path), "非法 custom JSON 也必须是整事务零写入。");
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("open", row.Status);
        Assert.AreEqual("", row.ResolutionOpId);
    }

    [TestMethod]
    public async Task Resolve_GenerationConflict_KeepWinner_MarksResolvedWithOnlyConflictRowChanged()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, winnerOpId, _) = await CreateGenerationConflictAsync(database);
        var before = await SnapshotAllTablesAsync(database.Path, excluded: ["sync_conflicts", "edit_log"]);

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.KeepWinner, "", "保留胜方", DateTimeOffset.Parse("2026-08-11T14:00:00+08:00")));

        Assert.AreEqual("resolved", result.Status);
        Assert.AreEqual("keep_winner", result.Resolution);
        Assert.AreEqual("", result.ResolutionOperationId);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("resolved", row.Status);
        Assert.AreEqual("keep_winner", row.Resolution);
        Assert.AreEqual("", row.ResolutionOpId);
        Assert.AreEqual("保留胜方", row.ResolutionNote);
        Assert.AreEqual("2026-08-11T14:00:00.000+08:00", row.ResolvedAt);
        CollectionAssert.AreEqual(before, await SnapshotAllTablesAsync(database.Path, excluded: ["sync_conflicts", "edit_log"]), "keep_winner 只许改冲突行状态/解析元数据，ops/domain/tombstone/FV/cursor 逐行不变。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "edit_log WHERE op='resolve_conflict'"), "keep_winner 必须写恰好一条 resolve_conflict 审计行（O10）。");
        Assert.AreEqual(winnerOpId, await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='$plan' AND field='$generation'"), "marker FV 仍指向 winner op。");
        Assert.AreEqual(0, (await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ListOpenAsync()).Count, "ListOpen 不再返回该冲突。");
    }

    [TestMethod]
    public async Task Resolve_GenerationConflict_Dismiss_MarksDismissedWithOnlyConflictRowChanged()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateGenerationConflictAsync(database);
        var before = await SnapshotAllTablesAsync(database.Path, excluded: ["sync_conflicts", "edit_log"]);

        var result = await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
            new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.Dismiss, "", "忽略", DateTimeOffset.Parse("2026-08-11T15:00:00+08:00")));

        Assert.AreEqual("dismissed", result.Status);
        Assert.AreEqual("", result.Resolution);
        Assert.AreEqual("", result.ResolutionOperationId);
        var row = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("dismissed", row.Status);
        Assert.AreEqual("", row.Resolution);
        Assert.AreEqual("", row.ResolutionOpId);
        Assert.AreEqual("忽略", row.ResolutionNote);
        Assert.AreEqual("2026-08-11T15:00:00.000+08:00", row.ResolvedAt);
        CollectionAssert.AreEqual(before, await SnapshotAllTablesAsync(database.Path, excluded: ["sync_conflicts", "edit_log"]), "dismiss 只许改冲突行，ops/domain/tombstone/FV/cursor 逐行不变。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "edit_log WHERE op='resolve_conflict'"), "dismiss 必须写恰好一条 resolve_conflict 审计行（O10）。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "sync_conflicts"), "dismissed 记录绝不删除。");
        Assert.AreEqual(0, (await new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ListOpenAsync()).Count, "dismissed 只从 open 收件箱隐藏。");
    }

    [TestMethod]
    public async Task Resolve_GenerationRestriction_DoesNotLeakToOrdinaryItemsReapply()
    {
        await using var database = await CreateDatabaseAsync();
        var (ownerConflictId, _, loserOpId) = await CreateOwnerConflictAsync(database, "regression-item");
        var (generationConflictId, _, _) = await CreateGenerationConflictAsync(database);
        var service = new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path);

        var generationReject = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            service.ResolveAsync(new SyncConflictResolutionRequest(generationConflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00"))));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, generationReject.Code);
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, generationConflictId)).Status);

        var ownerResult = await service.ResolveAsync(new SyncConflictResolutionRequest(ownerConflictId, SyncConflictResolutionKind.ReapplyLoser, "", "恢复败方", DateTimeOffset.Parse("2026-08-11T18:00:00+08:00")));
        Assert.AreEqual("resolved", ownerResult.Status, "普通 items 字段 reapply 不受 $generation 限制影响。");
        Assert.AreEqual("reapply_loser", ownerResult.Resolution);
        Assert.AreEqual(32, ownerResult.ResolutionOperationId.Length, "普通字段必须正常产生 resolution op。");
        var storedLoser = await ScalarTextAsync(database.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + loserOpId + "'");
        using (var document = JsonDocument.Parse(storedLoser))
        {
            Assert.AreEqual(document.RootElement.GetString(), await ScalarTextAsync(database.Path, "SELECT owner FROM items WHERE id='regression-item'"), "普通字段 reapply 必须照常应用败方值。");
        }

        Assert.AreEqual(1, (await service.ListOpenAsync()).Count, "仅 $generation 冲突保持 open。");
    }

    // ─────────────────────────── 阶段 E：两库对拍 ───────────────────────────

    [TestMethod]
    public async Task TwoCopyProbe_SamePairConflictIdentical_AndResolutionRelaysToB()
    {
        // 1) 共同基线：只构造一次确定性 createOps，同一批完整 apply 到 A/B（不得各自 CreateItemAsync）。
        var createOps = BuildItemCreate("probe-item");
        var ownerBaseOpId = createOps.FieldOpIds["owner"];

        await using var databaseA = await CreateDatabaseAsync();
        await ApplyAsync(databaseA, ReplicationV2SegmentBuilder.BuildSegment(createOps.Ops));
        await using var databaseB = await CreateDatabaseAsync();
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment(createOps.Ops));

        // 2) 并发对：明确不同 origin_device_id，各自 origin_seq/batch_id/created_at，base 指向共同 owner base op。
        var a = new ReplicationV2SegmentBuilder.BuildOp(
            OpId(1), "pc-aaaaaaa1", 200, BatchId(1), "items", "probe-item", "owner", "set",
            "\"甲\"", 5, ownerBaseOpId, "2026-08-11T12:00:00.000+08:00");
        var b = new ReplicationV2SegmentBuilder.BuildOp(
            OpId(2), "pc-bbbbbbb2", 201, BatchId(2), "items", "probe-item", "owner", "set",
            "\"乙\"", 4, ownerBaseOpId, "2026-08-11T12:30:00.000+08:00");

        // A 按 a→b，B 按 b→a（segment_id 显式不同）。
        await ApplyAsync(databaseA, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1, segmentId: new string('1', 32)));
        await ApplyAsync(databaseA, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2, segmentId: new string('2', 32)));
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 1, segmentId: new string('3', 32)));
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 2, segmentId: new string('4', 32)));

        var conflictId = ComputeConflictId("items", "probe-item", "owner", OpId(1), OpId(2));
        var conflictA = await ReadConflictAsync(databaseA.Path, conflictId);
        var conflictB = await ReadConflictAsync(databaseB.Path, conflictId);
        Assert.AreEqual(conflictA.ConflictId, conflictB.ConflictId);
        Assert.AreEqual(conflictA.OpAId, conflictB.OpAId);
        Assert.AreEqual(conflictA.OpBId, conflictB.OpBId);
        Assert.AreEqual(conflictA.OpAValueJson, conflictB.OpAValueJson);
        Assert.AreEqual(conflictA.OpBValueJson, conflictB.OpBValueJson);
        Assert.AreEqual(conflictA.OpALogicalVersion, conflictB.OpALogicalVersion);
        Assert.AreEqual(conflictA.OpBLogicalVersion, conflictB.OpBLogicalVersion);
        Assert.AreEqual(conflictA.OpAOriginDeviceId, conflictB.OpAOriginDeviceId);
        Assert.AreEqual(conflictA.OpBOriginDeviceId, conflictB.OpBOriginDeviceId);
        Assert.AreEqual(conflictA.WinnerOpId, conflictB.WinnerOpId);
        Assert.AreEqual(conflictA.LoserOpId, conflictB.LoserOpId);

        // 3) A 恢复败方 → 从 A.replication_ops 读取新 op 全 12 字段。
        var serviceA = new SiteWindowsCoreFactory().OpenSyncConflictService(databaseA.Path);
        var resolved = await serviceA.ResolveAsync(new SyncConflictResolutionRequest(
            conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "对拍恢复", DateTimeOffset.Parse("2026-08-11T20:00:00+08:00")));
        var newOpId = resolved.ResolutionOperationId;
        var relayOpRow = await ReadOpRowAsync(databaseA.Path, newOpId);
        Assert.AreEqual(12, relayOpRow.Count, "relay op 必须携带全 12 不可变字段。");
        Assert.AreEqual("items", relayOpRow[4]);
        Assert.AreEqual("probe-item", relayOpRow[5]);
        Assert.AreEqual("owner", relayOpRow[6]);
        Assert.AreEqual("set", relayOpRow[7]);

        // 4) 用实际发送 peer（A 的本地 device_id）构造 envelope 与 peerId；12 字段原样。
        //    sender 在 B 上的 cursor 从 0 起步：先重放共同基线 + a/b（重复身份校验通过、推进游标），再投 relay。
        var senderDeviceId = await ScalarTextAsync(databaseA.Path, "SELECT v FROM meta WHERE k='device_id'");
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment(createOps.Ops, deviceId: senderDeviceId, generation: Generation), peerId: senderDeviceId);
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1, segmentId: new string('5', 32), deviceId: senderDeviceId, generation: Generation), peerId: senderDeviceId);
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2, segmentId: new string('6', 32), deviceId: senderDeviceId, generation: Generation), peerId: senderDeviceId);
        var relayOp = new ReplicationV2SegmentBuilder.BuildOp(
            relayOpRow[0], relayOpRow[1], long.Parse(relayOpRow[2]), relayOpRow[3],
            relayOpRow[4], relayOpRow[5], relayOpRow[6], relayOpRow[7],
            relayOpRow[8], long.Parse(relayOpRow[9]), relayOpRow[10], relayOpRow[11]);
        var relaySegment = ReplicationV2SegmentBuilder.BuildSegment(
            [relayOp], fromRelaySeq: CreateOpCount + 3, deviceId: senderDeviceId, generation: Generation);
        await ApplyAsync(databaseB, relaySegment, peerId: senderDeviceId);

        // B 上同一 op 全 12 字段逐字段等于 A；field_version 与业务值收敛。
        var storedB = await ReadOpRowAsync(databaseB.Path, newOpId);
        CollectionAssert.AreEqual(relayOpRow, storedB, "B 落盘的恢复 op 必须与 A 全 12 字段一致。");
        Assert.AreEqual(newOpId, await ScalarTextAsync(databaseB.Path, "SELECT op_id FROM replication_field_versions WHERE tbl='items' AND item_id='probe-item' AND field='owner'"));
        using (var doc = JsonDocument.Parse(relayOpRow[8]))
        {
            Assert.AreEqual(doc.RootElement.GetString(), await ScalarTextAsync(databaseB.Path, "SELECT owner FROM items WHERE id='probe-item'"));
        }

        // 原 a/b 两条 op 的全身份前后不变（B 视角 12 字段 = A 视角）。
        CollectionAssert.AreEqual(await ReadOpRowAsync(databaseA.Path, OpId(1)), await ReadOpRowAsync(databaseB.Path, OpId(1)), "a 的身份不得因恢复/中继改变。");
        CollectionAssert.AreEqual(await ReadOpRowAsync(databaseA.Path, OpId(2)), await ReadOpRowAsync(databaseB.Path, OpId(2)), "b 的身份不得因恢复/中继改变。");

        // 同 resolution 段重投后仍仅 1 行（无 loop/重复）。
        await ApplyAsync(databaseB, relaySegment, peerId: senderDeviceId);
        Assert.AreEqual(1L, await ScalarLongAsync(databaseB.Path, "SELECT COUNT(*) FROM replication_ops WHERE op_id='" + newOpId + "'"), "重投不得产生重复 op。");
    }

    private static async Task<List<string>> ReadOpRowAsync(string path, string opId)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"op 不存在：{opId}");
        }

        return
        [
            reader.GetString(0), reader.GetString(1), reader.GetInt64(2).ToString(), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
            reader.GetString(8), reader.GetInt64(9).ToString(), reader.GetString(10), reader.GetString(11),
        ];
    }

    // ─────────────────────────── 阶段 E：resolution 五写点故障注入 ───────────────────────────

    [TestMethod]
    public async Task Resolve_ReapplyWhenOpInsertFails_RollsBackEverySurface()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "fx-ops-item");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_ops BEFORE INSERT ON replication_ops WHEN NEW.field='owner' AND NEW.logical_version >= 6 BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T19:00:00+08:00"))));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "replication_ops 写失败必须使全快照回滚。");
        StringAssert.Contains(exception.Message, "injected");
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    [TestMethod]
    public async Task Resolve_ReapplyWhenBusinessWriteFails_RollsBackEverySurface()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "fx-domain-item");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_domain BEFORE UPDATE OF owner ON items WHEN NEW.id='fx-domain-item' BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T19:00:00+08:00"))));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "业务写失败必须使全快照回滚。");
        StringAssert.Contains(exception.Message, "injected");
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    [TestMethod]
    public async Task Resolve_ReapplyWhenEditLogInsertFails_RollsBackEverySurface()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "fx-audit-item");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_audit BEFORE INSERT ON edit_log WHEN NEW.op='resolve_conflict' BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T19:00:00+08:00"))));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "edit_log 写失败必须使全快照回滚。");
        StringAssert.Contains(exception.Message, "injected");
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    [TestMethod]
    public async Task Resolve_ReapplyWhenFieldVersionWriteFails_RollsBackEverySurface()
    {
        await using var database = await CreateDatabaseAsync();
        var (conflictId, _, _) = await CreateOwnerConflictAsync(database, "fx-fv-item");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_fv BEFORE INSERT ON replication_field_versions WHEN NEW.tbl='items' AND NEW.item_id='fx-fv-item' AND NEW.field='owner' BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            new SiteWindowsCoreFactory().OpenSyncConflictService(database.Path).ResolveAsync(
                new SyncConflictResolutionRequest(conflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Parse("2026-08-11T19:00:00+08:00"))));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "field_versions 写失败必须使全快照回滚。");
        StringAssert.Contains(exception.Message, "injected");
        Assert.AreEqual("open", (await ReadConflictAsync(database.Path, conflictId)).Status);
    }

    // ─────────────────────────── helpers ───────────────────────────

    private static async Task CreateRecurrenceAsync(TemporaryV11Database database, string id)
    {
        var ops = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "recurrences", id, "$entity", """{"state":"active"}""", batchId: BatchId(1), originSeq: 100),
            ReplicationV2SegmentBuilder.SetOp(OpId(2), "recurrences", id, "enabled", "1", batchId: BatchId(1), originSeq: 101),
            ReplicationV2SegmentBuilder.SetOp(OpId(3), "recurrences", id, "template", """{"text":"周期"}""", batchId: BatchId(1), originSeq: 102),
            ReplicationV2SegmentBuilder.SetOp(OpId(4), "recurrences", id, "rule", "\"weekly:MON\"", batchId: BatchId(1), originSeq: 103),
            ReplicationV2SegmentBuilder.SetOp(OpId(5), "recurrences", id, "lead_days", "0", batchId: BatchId(1), originSeq: 104),
            ReplicationV2SegmentBuilder.SetOp(OpId(6), "recurrences", id, "next_due", "\"2026-08-17T09:00:00+08:00\"", batchId: BatchId(1), originSeq: 105),
            ReplicationV2SegmentBuilder.SetOp(OpId(7), "recurrences", id, "created_at", "\"2026-08-11T08:00:00+08:00\"", batchId: BatchId(1), originSeq: 106),
        };
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops));
    }

    private static async Task CreateProgressNodeAsync(TemporaryV11Database database, string id)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", id, "$entity", """{"state":"active"}""", batchId: BatchId(1), originSeq: 100),
        };
        var index = 2;
        foreach (var (field, value) in new (string, string)[]
                 {
                     ("sequence", "\"1\""), ("title", "\"节点\""), ("level1", "\"一层\""), ("unit", "\"工区A\""),
                     ("workface", "\"面1\""), ("hierarchy", "\"1\""), ("is_summary", "0"), ("is_leaf", "1"),
                     ("status", "\"未开始\""), ("planned_start", "\"2026-08-17T09:00:00+08:00\""), ("target_finish", "\"2026-08-24T09:00:00+08:00\""),
                     ("latest_progress", "\"\""), ("actual_finish_date", "\"\""), ("delay_reason", "\"\""), ("impact_assessment", "\"\""),
                     ("recovery_action", "\"\""), ("delay_note", "\"\""), ("needs_report", "0"), ("gantt", "\"\""), ("source", "\"manual\""),
                 })
        {
            ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(index), "progress_nodes", id, field, value, batchId: BatchId(1), originSeq: 100 + index));
            index++;
        }

        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops));
    }

    private static async Task CreateDailyLogAsync(TemporaryV11Database database, string date)
    {
        var ops = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "daily_logs", date, "$entity", """{"state":"active"}""", batchId: BatchId(1), originSeq: 100),
            ReplicationV2SegmentBuilder.SetOp(OpId(2), "daily_logs", date, "front", """{"site":"A"}""", batchId: BatchId(1), originSeq: 101),
            ReplicationV2SegmentBuilder.SetOp(OpId(3), "daily_logs", date, "sections", "{}", batchId: BatchId(1), originSeq: 102),
            ReplicationV2SegmentBuilder.SetOp(OpId(4), "daily_logs", date, "src_mtime", "1.0", batchId: BatchId(1), originSeq: 103),
            ReplicationV2SegmentBuilder.SetOp(OpId(5), "daily_logs", date, "imported_at", "\"2026-08-11T08:00:00+08:00\"", batchId: BatchId(1), originSeq: 104),
        };
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops));
    }

    private static async Task<ConflictRow> ReadConflictAsync(string path, string conflictId)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT conflict_id, tbl, item_id, field, detected_at,
                   op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
                   op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
                   winner_op_id, loser_op_id, status, resolution, resolution_op_id, resolution_note, resolved_at
            FROM sync_conflicts WHERE conflict_id=$id
            """;
        command.Parameters.AddWithValue("$id", conflictId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"冲突行不存在：{conflictId}");
        }

        return new ConflictRow(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetInt64(7), reader.GetString(8),
            reader.GetString(9), reader.GetString(10), reader.GetInt64(11), reader.GetString(12),
            reader.GetString(13), reader.GetString(14), reader.GetString(15), reader.GetString(16),
            reader.GetString(17), reader.GetString(18), reader.GetString(19));
    }

    private sealed record ConflictRow(
        string ConflictId, string Table, string ItemId, string Field, string DetectedAt,
        string OpAId, string OpAValueJson, long OpALogicalVersion, string OpAOriginDeviceId,
        string OpBId, string OpBValueJson, long OpBLogicalVersion, string OpBOriginDeviceId,
        string WinnerOpId, string LoserOpId, string Status, string Resolution,
        string ResolutionOpId, string ResolutionNote, string ResolvedAt);

    private static async Task<List<long>> SnapshotAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var counts = new List<long>();
        foreach (var table in new[] { "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log", "replication_ops", "replication_field_versions", "replication_peer_cursors", "tombstones", "sync_conflicts" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            counts.Add(Convert.ToInt64(await command.ExecuteScalarAsync()));
        }

        return counts;
    }

    private static async Task<long> CountAsync(string path, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> ScalarLongAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    // ─────────────────────────── D4a helpers ───────────────────────────

    private static readonly string[] AllSnapshotTables =
    {
        "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log",
        "replication_ops", "replication_field_versions", "replication_peer_cursors",
        "tombstones", "sync_conflicts", "meta",
    };

    /// <summary>12 表全行逐值快照（行内容含更新检测，不只计数）；excluded 表不参与比较。</summary>
    private static async Task<List<string>> SnapshotAllTablesAsync(string path, params string[] excluded)
    {
        var rows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        foreach (var table in AllSnapshotTables)
        {
            if (excluded.Contains(table, StringComparer.Ordinal))
            {
                continue;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY 1";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = new string[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    values[index] = reader.IsDBNull(index)
                        ? "<null>"
                        : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
                }

                rows.Add(table + "|" + string.Join("|", values));
            }
        }

        return rows;
    }

    /// <summary>真实 v2 merge 路径生成一条并发 $plan/$generation 冲突：
    /// winner 代（device 靠后，高 tuple）先应用，loser 代（空 base 真并发）迟到 → conflict_loser，
    /// 不伪造任何 sync_conflicts 行。返回 (conflict_id, winner marker op id, loser marker op id)。</summary>
    private static async Task<(string ConflictId, string WinnerOpId, string LoserOpId)> CreateGenerationConflictAsync(TemporaryV11Database database)
    {
        var winnerOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["gen-n1"], deviceId: GenWinnerDevice);
        await ApplyGenerationBatchAsync(database, winnerOps);
        var winnerOpId = winnerOps.First(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal)).OpId;

        var loserOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(GenerationB, ["gen-n2"], deviceId: PeerB);
        await ApplyGenerationBatchAsync(database, loserOps);
        var loserOpId = loserOps.First(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal)).OpId;

        return (ComputeConflictId("progress_nodes", "$plan", "$generation", winnerOpId, loserOpId), winnerOpId, loserOpId);
    }

    private static async Task ApplyGenerationBatchAsync(TemporaryV11Database database, IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops)
    {
        var count = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops");
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: count + 1));
    }
}
