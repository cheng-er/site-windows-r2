using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-032 §8.2：接收/合并引擎矩阵；§8.4：故障注入。wire relay 按游标连续性显式核算。</summary>
[TestClass]
public sealed class ReplicationV2MergeTests
{
    private const string PeerA = "pc-abcdefgh";
    private const string GenerationA = "a0000000000000000000000000000001";
    private const string PeerB = "pc-ijklmnop";
    private const string GenerationB = "d0000000000000000000000000000004";
    private const int CreateOpCount = 32; // $entity + 31 冻结字段

    [TestMethod]
    public async Task FirstSeenApply_ReallocatesLocalRelayAndRetainsIdentity()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "item-1");

        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"第一版\"", logicalVersion: 2, originSeq: 200, batchId: BatchId(1), baseOpId: created.FieldOpIds["text"]),
        ], fromRelaySeq: CreateOpCount + 1);

        var result = await ApplyAsync(database, segment);

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.AppliedRegisterCount);
        var ops = await ReadOpsAsync(database.Path);
        var applied = ops.Single(op => op.OpId == OpId(1));
        Assert.AreEqual(PeerA, applied.OriginDeviceId);
        Assert.AreEqual(200L, applied.OriginSeq);
        Assert.AreEqual(BatchId(1), applied.BatchId);
        Assert.AreEqual(2L, applied.LogicalVersion);
        Assert.AreEqual("第一版", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='item-1'"));
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND field='text'"));
        Assert.AreEqual(BatchId(1), await ScalarTextAsync(database.Path,
            "SELECT batch_id FROM edit_log WHERE source='c2c-v2' AND field='text' ORDER BY id DESC LIMIT 1"),
            "V2 merge 审计必须复用入站 operation.BatchId。");
    }

    [TestMethod]
    public async Task DuplicateReplay_SamePeerOnceAndTenTimesIsIdempotent()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "item-1");
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"甲\"", originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, segment);
        var auditAfterFirst = await CountAsync(database.Path, "edit_log");

        var replay = await ApplyAsync(database, segment);

        Assert.IsTrue(replay.Skipped);
        Assert.AreEqual(1, replay.DuplicateOperationCount);
        Assert.AreEqual(0, replay.InsertedOperationCount);
        Assert.AreEqual(CreateOpCount + 1, await CountAsync(database.Path, "replication_ops"));
        Assert.AreEqual(auditAfterFirst, await CountAsync(database.Path, "edit_log"), "重放不得重复审计。");

        for (var index = 0; index < 10; index++)
        {
            await ApplyAsync(database, segment);
        }

        Assert.AreEqual(CreateOpCount + 1, await CountAsync(database.Path, "replication_ops"));
        Assert.AreEqual(auditAfterFirst, await CountAsync(database.Path, "edit_log"));
    }

    [TestMethod]
    public async Task SameOperationThroughSecondPeer_StaysOneRowAndAdvancesSecondCursor()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "item-1");
        var first = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"甲\"", baseOpId: created.FieldOpIds["text"], originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, first);

        // 同一第三方操作（origin=pc-abcdefgh）经第二 peer 以 from=1 送达；不可变身份必须原样保留。
        var second = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"甲\"", baseOpId: created.FieldOpIds["text"], originSeq: 200),
        ], deviceId: PeerB, generation: GenerationB);
        var result = await ApplyAsync(database, second, peerId: PeerB, generation: GenerationB);

        Assert.AreEqual(1, result.DuplicateOperationCount);
        Assert.AreEqual(0, result.InsertedOperationCount);
        Assert.AreEqual(CreateOpCount + 1, await CountAsync(database.Path, "replication_ops"), "同操作经第二 peer 不得产生第二行。");
        var cursor = await ReadCursorAsync(database.Path, PeerB);
        Assert.AreEqual(1L, cursor.RelayCursor, "第二 peer 的游标可推进。");
    }

    [TestMethod]
    public async Task IdentityCollision_ByOpIdAndByOriginSequence_RollsBackWholeSegment()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "item-1");
        var first = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"甲\"", baseOpId: created.FieldOpIds["text"], originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, first);
        var opsBefore = await CountAsync(database.Path, "replication_ops");

        var collidingPayload = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "item-1", "text", "\"乙\"", originSeq: 201),
        ], fromRelaySeq: CreateOpCount + 2);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, collidingPayload));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        Assert.AreEqual(opsBefore, await CountAsync(database.Path, "replication_ops"), "冲突分段必须整体回滚。");

        var collidingOrigin = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "item-1", "text", "\"丙\"", originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 2);
        exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, collidingOrigin));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        Assert.AreEqual(opsBefore, await CountAsync(database.Path, "replication_ops"));
    }

    [TestMethod]
    public async Task Ancestry_DirectAndTransitiveSuccessor()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "text", "\"甲\"", logicalVersion: 2, baseOpId: created.FieldOpIds["text"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "text", "\"乙\"", logicalVersion: 3, baseOpId: OpId(1), originSeq: 201, batchId: BatchId(2));
        var d = ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "x", "text", "\"丁\"", logicalVersion: 4, baseOpId: OpId(2), originSeq: 202, batchId: BatchId(3));
        var first = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a, b, d], fromRelaySeq: CreateOpCount + 1));
        Assert.AreEqual(0, first.Conflicts.Count);
        Assert.AreEqual("丁", await EffectiveTextAsync(database.Path, "x"));

        var e = ReplicationV2SegmentBuilder.SetOp(OpId(4), "items", "x", "text", "\"戊\"", logicalVersion: 5, baseOpId: OpId(3), originSeq: 203, batchId: BatchId(4));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([e], fromRelaySeq: CreateOpCount + 4));
        Assert.AreEqual("戊", await EffectiveTextAsync(database.Path, "x"));
    }

    [TestMethod]
    public async Task Ancestry_SharedBaseSiblingsAreConcurrent_AndAncestorIsStale()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");

        // C 与 B 都以「尚未投递的 A」为 base：C 先应用（首见，无当前有效）。
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "text", "\"甲\"", logicalVersion: 2, baseOpId: created.FieldOpIds["text"], originSeq: 200, batchId: BatchId(1));
        var c = ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "x", "text", "\"丙\"", logicalVersion: 4, baseOpId: OpId(1), originSeq: 202, batchId: BatchId(3));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([c], fromRelaySeq: CreateOpCount + 1));
        Assert.AreEqual("丙", await EffectiveTextAsync(database.Path, "x"));

        // B(base=A) 与 C 是共享 base 的兄弟 → 并发（不是 stale）；全序 C(4) 胜 B(3)。
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "text", "\"乙\"", logicalVersion: 3, baseOpId: OpId(1), originSeq: 201, batchId: BatchId(2));
        var siblingResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        Assert.AreEqual(1, siblingResult.Conflicts.Count, "共享 base 的兄弟必须判并发并返回冲突。");
        Assert.AreEqual("lww", siblingResult.Conflicts[0].Reason);
        Assert.AreEqual("丙", await EffectiveTextAsync(database.Path, "x"));
        Assert.AreEqual(CreateOpCount + 2, await CountAsync(database.Path, "replication_ops"), "败者必须保留。");

        // 祖先 A 最后到达（首见）→ 当前 C 的链可达 A → stale。
        var staleResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 3));
        Assert.AreEqual(1, staleResult.RetainedStaleCount);
        Assert.AreEqual("丙", await EffectiveTextAsync(database.Path, "x"), "stale 不得改变有效值。");
    }

    [TestMethod]
    public async Task Ancestry_MissingBaseIsConcurrent_CycleAndCrossRegisterAreCorruption()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "x");
        var missing = ReplicationV2SegmentBuilder.SetOp(
            OpId(3), "items", "x", "text", "\"缺基\"", logicalVersion: 2, baseOpId: OpId(9), originSeq: 200);
        var missingResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([missing], fromRelaySeq: CreateOpCount + 1));
        Assert.AreEqual(1, missingResult.Conflicts.Count, "缺失 base 终止证明 → 并发。");

        // 环：x.base=y 且 y.base=x。
        await using var database2 = await CreateDatabaseAsync();
        await CreateItemAsync(database2, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "text", "\"甲\"", logicalVersion: 2, originSeq: 200, batchId: BatchId(1));
        await ApplyAsync(database2, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        var x = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "text", "\"环X\"", logicalVersion: 3, baseOpId: OpId(3), originSeq: 201, batchId: BatchId(2));
        var y = ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "x", "text", "\"环Y\"", logicalVersion: 4, baseOpId: OpId(2), originSeq: 202, batchId: BatchId(3));
        var cycleException = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database2, ReplicationV2SegmentBuilder.BuildSegment([x, y], fromRelaySeq: CreateOpCount + 2)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, cycleException.Code);
        Assert.AreEqual(CreateOpCount + 1, await CountAsync(database2.Path, "replication_ops"), "成环分段必须整体回滚。");

        // 跨寄存器链边。
        await using var database3 = await CreateDatabaseAsync();
        await CreateItemAsync(database3, "x");
        var otherField = ReplicationV2SegmentBuilder.SetOp(OpId(5), "items", "x", "owner", "\"甲\"", logicalVersion: 2, originSeq: 200, batchId: BatchId(1));
        await ApplyAsync(database3, ReplicationV2SegmentBuilder.BuildSegment([otherField], fromRelaySeq: CreateOpCount + 1));
        var crossRegister = ReplicationV2SegmentBuilder.SetOp(OpId(6), "items", "x", "text", "\"跨寄存器\"", logicalVersion: 3, baseOpId: OpId(5), originSeq: 201);
        var crossException = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database3, ReplicationV2SegmentBuilder.BuildSegment([crossRegister], fromRelaySeq: CreateOpCount + 2)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, crossException.Code);
    }

    [TestMethod]
    public async Task ConcurrentSameField_ConvergesAndKeepsLoser()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");

        // a 先应用（base=创建批 owner，后继）。
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));

        // b（base=创建批 owner）与 a 并发 → 全序 b(4) 输给 a(5) → conflict_loser。
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        var loserResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        Assert.AreEqual(1, loserResult.Conflicts.Count);
        Assert.AreEqual("lww", loserResult.Conflicts[0].Reason);
        Assert.AreEqual("甲", await EffectiveTextAsync(database.Path, "x", "owner"));

        // c（base=创建批 owner）与 a 并发 → 全序 c(9) 胜出 → conflict_winner。
        var c = ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "x", "owner", "\"丙\"", logicalVersion: 9, baseOpId: created.FieldOpIds["owner"], originSeq: 202, batchId: BatchId(3));
        var winnerResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([c], fromRelaySeq: CreateOpCount + 3));
        Assert.AreEqual(1, winnerResult.Conflicts.Count);
        Assert.AreEqual("丙", await EffectiveTextAsync(database.Path, "x", "owner"));

        // 败者保留；审计同时含 conflict_winner 与 conflict_loser。
        Assert.AreEqual(CreateOpCount + 3, await CountAsync(database.Path, "replication_ops"), "败者操作必须保留。");
        var auditResults = await ReadAuditResultsAsync(database.Path);
        Assert.IsTrue(auditResults.Contains("conflict_winner"), "胜者审计缺失。");
        Assert.IsTrue(auditResults.Contains("conflict_loser"), "败者审计缺失。");
    }

    [TestMethod]
    public async Task ConcurrentDifferentFields_BothSurvive()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 1, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "priority", "\"督办\"", logicalVersion: 1, baseOpId: created.FieldOpIds["priority"], originSeq: 201, batchId: BatchId(2));
        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a, b], fromRelaySeq: CreateOpCount + 1));

        Assert.AreEqual(0, result.Conflicts.Count, "不同字段是不同寄存器，不产生冲突。");
        Assert.AreEqual("甲", await EffectiveTextAsync(database.Path, "x", "owner"));
        Assert.AreEqual("督办", await EffectiveTextAsync(database.Path, "x", "priority"));
    }

    [TestMethod]
    public async Task LegacyRowWithoutEntityVersion_IsImplicitlyActive()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at, status, sync_rev) VALUES('legacy-1', 'task', '旧', '2026-08-11T08:00:00+08:00', '2026-08-11T08:00:00+08:00', '未处理', 1)");

        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "legacy-1", "status", "\"跟进中\"", originSeq: 200),
        ]);
        var result = await ApplyAsync(database, segment);

        Assert.AreEqual(1, result.AppliedRegisterCount);
        Assert.AreEqual("跟进中", await ScalarTextAsync(database.Path, "SELECT status FROM items WHERE id='legacy-1'"));
        Assert.AreEqual(0, await CountAsync(database.Path, "tombstones"));
    }

    [TestMethod]
    public async Task EntityLifecycle_DeleteBlocksFieldsAndRestoreReconstructs()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("i1", 1);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));

        var deleteSeg = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(60), "items", "i1", "$entity", "null", kind: "delete", logicalVersion: 2, baseOpId: created.EntityOpId, batchId: BatchId(60), originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, deleteSeg);
        Assert.AreEqual(1, await CountAsync(database.Path, "tombstones"));
        Assert.AreEqual(1, await ScalarLongAsync(database.Path, "SELECT archived FROM items WHERE id='i1'"));

        var blocked = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(61), "items", "i1", "text", "\"旧文本\"", logicalVersion: 2, baseOpId: created.FieldOpIds["text"], batchId: BatchId(61), originSeq: 201),
        ], fromRelaySeq: CreateOpCount + 2);
        var blockedResult = await ApplyAsync(database, blocked);
        Assert.AreEqual(1, blockedResult.BlockedByDeleteCount);
        Assert.AreEqual(1, await ScalarLongAsync(database.Path, "SELECT archived FROM items WHERE id='i1'"), "不得复活。");

        var restore = BuildItemCreate("i1", 3, originSeqBase: 2000);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(restore.Ops, fromRelaySeq: CreateOpCount + 3));
        Assert.AreEqual(0, await CountAsync(database.Path, "tombstones"), "恢复必须清墓碑。");
        Assert.AreEqual("新建", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='i1'"));
    }

    [TestMethod]
    public async Task IncompleteRestore_IsDomainInvariantViolation()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("i2", 1);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(70), "items", "i2", "$entity", "null", kind: "delete", logicalVersion: 2, baseOpId: created.EntityOpId, batchId: BatchId(70), originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1));

        var incomplete = BuildItemCreate("i2", 3, excludeFields: new[] { "text" }, originSeqBase: 2000);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(incomplete.Ops, fromRelaySeq: CreateOpCount + 2)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        Assert.AreEqual(1, await CountAsync(database.Path, "tombstones"), "失败的恢复必须整体回滚。");
    }

    [TestMethod]
    public async Task TimelineUnion_NoDuplicatesAndMissingParentFails()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("t1", 1);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));

        var eventA = ReplicationV2SegmentBuilder.TimelineAppendOp("t1", OpId(80), "事件A");
        var eventB = ReplicationV2SegmentBuilder.TimelineAppendOp("t1", OpId(81), "事件B");
        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([eventA, eventB], fromRelaySeq: CreateOpCount + 1));
        Assert.AreEqual(2, result.TimelineAddedCount);

        var eventC = ReplicationV2SegmentBuilder.TimelineAppendOp("t1", OpId(82), "事件A", originSeq: 200);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([eventC], fromRelaySeq: CreateOpCount + 3));
        Assert.AreEqual(3, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM timeline WHERE item_id='t1'"), "同值不同 ID 不得去重。");
        Assert.AreEqual(3, await ScalarLongAsync(database.Path, "SELECT COUNT(DISTINCT event_id) FROM timeline WHERE item_id='t1'"));

        var orphan = ReplicationV2SegmentBuilder.TimelineAppendOp("no-such-item", OpId(83), "孤儿", originSeq: 201);
        var before = await CountAsync(database.Path, "timeline");
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([orphan], fromRelaySeq: CreateOpCount + 4)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        Assert.AreEqual(before, await CountAsync(database.Path, "timeline"), "孤儿事件必须整体回滚。");
    }

    [TestMethod]
    public async Task ClosedState_CloseBeatsHigherOrderOpenAndLaterNonCloseIsRetained()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("c1", 1);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));

        var closeOps = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(90), "items", "c1", "status", "\"已闭环\"", logicalVersion: 2, baseOpId: created.FieldOpIds["status"], batchId: BatchId(90), originSeq: 200),
            ReplicationV2SegmentBuilder.SetOp(OpId(91), "items", "c1", "result", "\"验收通过\"", logicalVersion: 2, baseOpId: created.FieldOpIds["result"], batchId: BatchId(90), originSeq: 201),
            ReplicationV2SegmentBuilder.SetOp(OpId(92), "items", "c1", "closed_at", "\"2026-08-11T10:00:00+08:00\"", logicalVersion: 2, baseOpId: created.FieldOpIds["closed_at"], batchId: BatchId(90), originSeq: 202),
            ReplicationV2SegmentBuilder.SetOp(OpId(93), "items", "c1", "closed_by", "\"pc-abcdefgh\"", logicalVersion: 2, baseOpId: created.FieldOpIds["closed_by"], batchId: BatchId(90), originSeq: 203),
        };
        var openOps = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(94), "items", "c1", "status", "\"处理中\"", logicalVersion: 3, baseOpId: created.FieldOpIds["status"], batchId: BatchId(94), originSeq: 204),
        };

        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(closeOps, fromRelaySeq: CreateOpCount + 1));
        var openResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(openOps, fromRelaySeq: CreateOpCount + 5));

        Assert.AreEqual(1, openResult.Conflicts.Count);
        Assert.AreEqual("closed_state", openResult.Conflicts[0].Reason);
        Assert.AreEqual("已闭环", await ScalarTextAsync(database.Path, "SELECT status FROM items WHERE id='c1'"));
        Assert.AreEqual("验收通过", await ScalarTextAsync(database.Path, "SELECT result FROM items WHERE id='c1'"));
        Assert.AreEqual("2026-08-11T10:00:00+08:00", await ScalarTextAsync(database.Path, "SELECT closed_at FROM items WHERE id='c1'"), "闭环组必须相干应用。");

        var laterOpen = ReplicationV2SegmentBuilder.SetOp(OpId(95), "items", "c1", "status", "\"未处理\"", logicalVersion: 9, baseOpId: OpId(90), batchId: BatchId(95), originSeq: 205);
        var laterResult = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([laterOpen], fromRelaySeq: CreateOpCount + 6));
        Assert.AreEqual(1, laterResult.RetainedStaleCount);
        Assert.AreEqual("已闭环", await ScalarTextAsync(database.Path, "SELECT status FROM items WHERE id='c1'"), "后续非闭环不得重开。");
    }

    [TestMethod]
    public async Task IncompleteClosureGroup_IsDomainInvariantViolation()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("c2", 1);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));

        var incompleteClose = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(96), "items", "c2", "status", "\"已闭环\"", logicalVersion: 2, baseOpId: created.FieldOpIds["status"], batchId: BatchId(96), originSeq: 200),
            ReplicationV2SegmentBuilder.SetOp(OpId(97), "items", "c2", "result", "\"结果\"", logicalVersion: 2, baseOpId: created.FieldOpIds["result"], batchId: BatchId(96), originSeq: 201),
            ReplicationV2SegmentBuilder.SetOp(OpId(98), "items", "c2", "closed_at", "\"2026-08-11T10:00:00+08:00\"", logicalVersion: 2, baseOpId: created.FieldOpIds["closed_at"], batchId: BatchId(96), originSeq: 202),
        };

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(incompleteClose, fromRelaySeq: CreateOpCount + 1)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        Assert.AreEqual("未处理", await ScalarTextAsync(database.Path, "SELECT status FROM items WHERE id='c2'"), "闭环组不完整必须整体回滚。");
    }

    [TestMethod]
    public async Task LocalOnlySentinels_AreUntouchedByMerge()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at, status, sync_rev, sj_last_status) VALUES('sentinel', 'task', '旧', '2026-08-11T08:00:00+08:00', '2026-08-11T08:00:00+08:00', '未处理', 1, '手机态')");

        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "sentinel", "text", "\"新文本\"", originSeq: 200),
        ]);
        await ApplyAsync(database, segment);

        Assert.AreEqual("手机态", await ScalarTextAsync(database.Path, "SELECT sj_last_status FROM items WHERE id='sentinel'"), "sj_last_status 不得被触碰。");
    }

    [TestMethod]
    public async Task Cursor_GapOverlapReplayAndResetAreStructured()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "i1");
        var seg1 = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "i1", "text", "\"一\"", originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, seg1);

        // 缺口：游标=34，from=36。
        var gap = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "i2", "text", "\"二\"", originSeq: 201),
        ], fromRelaySeq: CreateOpCount + 3);
        var gapException = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, gap));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.CursorGap, gapException.Code);
        Assert.AreEqual((long)CreateOpCount + 1, (await ReadCursorAsync(database.Path, PeerA)).RelayCursor, "缺口不得推进游标。");

        // 部分重叠：from=34（游标 34 落在 34..35 内）。
        var overlap = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "i3", "text", "\"三\"", originSeq: 202),
            ReplicationV2SegmentBuilder.SetOp(OpId(4), "items", "i4", "text", "\"四\"", originSeq: 203),
        ], fromRelaySeq: CreateOpCount + 1);
        var overlapException = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, overlap));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.CursorOverlap, overlapException.Code);

        // 旧段重放 → Skipped。
        var replay = await ApplyAsync(database, seg1);
        Assert.IsTrue(replay.Skipped);
        Assert.AreEqual(1, replay.DuplicateOperationCount);

        // reset-required：peer head=36，本机仅到 34。
        var resetSeg = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(9), "items", "i9", "text", "\"九\"", originSeq: 204),
        ], fromRelaySeq: CreateOpCount + 3);
        var resetException = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, resetSeg, peerFirstRelaySeq: CreateOpCount + 3));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.ResetRequired, resetException.Code);
        Assert.IsTrue(resetException.ResetRequired);
        Assert.AreEqual((long)CreateOpCount + 2, resetException.ExpectedRelaySeq);
    }

    [TestMethod]
    public async Task Cursor_GenerationMismatchAndNoV1CursorMutation()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "i1");
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "i1", "text", "\"一\"", originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1);
        await ApplyAsync(database, segment);
        await database.ExecuteAsync("INSERT INTO meta(k, v) VALUES('peer_cursor:pc-abcdefgh', '7')");

        var mismatch = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment, generation: GenerationB));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.GenerationMismatch, mismatch.Code);
        Assert.AreEqual("7", await ScalarTextAsync(database.Path, "SELECT v FROM meta WHERE k='peer_cursor:pc-abcdefgh'"), "v1 游标不得被改动。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM meta WHERE k IN ('replication_endpoint_generation','replication_baseline_id','replication_authority_device_id')"));
        Assert.AreEqual("2.4", await ScalarTextAsync(database.Path, "SELECT v FROM meta WHERE k='schema_version'"));
        Assert.AreEqual("shadow", await ScalarTextAsync(database.Path, "SELECT v FROM meta WHERE k='replication_v2_mode'"));
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sync_conflicts'"), "迁移必须创建 sync_conflicts 表。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "成功 apply 段中的真实并发必须先落冲突行。");
        var conflictBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts");
        var rejected = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment, generation: GenerationB));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.GenerationMismatch, rejected.Code);
        Assert.AreEqual(conflictBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "拒绝路径不得写冲突行。");
    }

    [TestMethod]
    public async Task FaultInjection_EveryWritePointRollsBackAllSurfaces()
    {
        var injectionPoints = new (string Name, string Trigger, Func<ReplicationV2SegmentBuilder.BuildOp[]> Build)[]
        {
            ("ops-insert", "CREATE TRIGGER fail_ops BEFORE INSERT ON replication_ops WHEN NEW.tbl='recurrences' BEGIN SELECT RAISE(ABORT,'injected'); END",
                () => new[] { ReplicationV2SegmentBuilder.SetOp(OpId(1), "recurrences", "r1", "enabled", "1", originSeq: 200) }),
            ("domain-write", "CREATE TRIGGER fail_domain BEFORE INSERT ON items WHEN NEW.id='fx-item' BEGIN SELECT RAISE(ABORT,'injected'); END",
                () => BuildItemCreate("fx-item", 1, originSeqBase: 2000).Ops),
            ("audit-write", "CREATE TRIGGER fail_audit BEFORE INSERT ON edit_log WHEN NEW.source='c2c-v2' BEGIN SELECT RAISE(ABORT,'injected'); END",
                () => BuildItemCreate("fx-item", 1, originSeqBase: 2000).Ops),
            ("field-version", "CREATE TRIGGER fail_fv BEFORE INSERT ON replication_field_versions WHEN NEW.tbl='progress_nodes' BEGIN SELECT RAISE(ABORT,'injected'); END",
                () => new[] { ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "p1", "status", "\"未开始\"", originSeq: 200) }),
        };

        foreach (var (name, trigger, build) in injectionPoints)
        {
            await using var database = await CreateDatabaseAsync();
            await database.ExecuteAsync(trigger);
            if (name == "field-version")
            {
                await database.ExecuteAsync(
                    "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('p1', '1', '节点', '2026-08-11T08:00:00+08:00')");
            }

            var before = await SnapshotAsync(database.Path);

            await Assert.ThrowsExceptionAsync<SqliteException>(() =>
                ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(build())));

            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), $"{name} 注入后必须整体回滚。");
            Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));
        }
    }

    [TestMethod]
    public async Task FaultInjection_FinalCursorWrite_RollsBackAndRunsTenTimes()
    {
        for (var run = 0; run < 10; run++)
        {
            await using var database = await CreateDatabaseAsync();
            await database.ExecuteAsync(
                """
                CREATE TRIGGER fail_cursor
                BEFORE INSERT ON replication_peer_cursors
                BEGIN SELECT RAISE(ABORT, 'injected'); END
                """);
            var before = await SnapshotAsync(database.Path);

            await Assert.ThrowsExceptionAsync<SqliteException>(() =>
                ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(BuildItemCreate("fx-item", 1, originSeqBase: 2000).Ops)));

            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), $"run {run}: 游标末写失败必须回滚全部表面。");
            Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));
        }
    }

    private static string OpId(int n) => $"0000000000000000000000000000{n:D4}";

    private const int RecurrenceCreateOpCount = 7;

    // ─────────────────────────── 纠偏 C 组：多实体完整 batch ───────────────────────────

    [TestMethod]
    public async Task MultiEntityBatch_ItemsAAndB_UpdatesEachFieldIndependently()
    {
        await using var database = await CreateDatabaseAsync();
        var createdA = BuildItemCreate("multi-a", 1, originSeqBase: 100);
        var createdB = BuildItemCreate("multi-b", 1, originSeqBase: 1000, opIdBase: 200);
        var createOps = createdA.Ops.Concat(
            createdB.Ops.Select(op => op with { BatchId = BatchId(201) })).ToArray();
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(createOps));

        var batchId = BatchId(500);
        var ops = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(501), "items", "multi-a", "text", "\"甲改\"", logicalVersion: 2, baseOpId: createdA.FieldOpIds["text"], originSeq: 600, batchId: batchId),
            ReplicationV2SegmentBuilder.SetOp(OpId(502), "items", "multi-b", "owner", "\"乙主\"", logicalVersion: 2, baseOpId: createdB.FieldOpIds["owner"], originSeq: 601, batchId: batchId),
        };
        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: CreateOpCount * 2 + 1));

        Assert.AreEqual(2, result.AppliedRegisterCount);
        Assert.AreEqual("甲改", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='multi-a'"));
        Assert.AreEqual("乙主", await ScalarTextAsync(database.Path, "SELECT owner FROM items WHERE id='multi-b'"));
        Assert.AreEqual("新建", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='multi-b'"), "B 的 text 不得被 A 的批改动。");
        Assert.AreEqual(OpId(501), await EffectiveOpIdAsync(database.Path, "multi-a", "text"));
        Assert.AreEqual(OpId(502), await EffectiveOpIdAsync(database.Path, "multi-b", "owner"));
    }

    [TestMethod]
    public async Task MultiEntityBatch_TwoProgressNodeCreates_LandBothRows()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = BatchId(510);
        var node1 = BuildNodeCreate("pn-a", 1, batchId, 700, OpId(511));
        var node2 = BuildNodeCreate("pn-b", 1, batchId, 750, OpId(512));
        var ops = node1.Concat(node2).ToArray();

        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops));

        Assert.AreEqual(2, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        Assert.AreEqual("节点甲", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='pn-a'"));
        Assert.AreEqual("节点乙", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='pn-b'"));
        Assert.IsTrue(result.AppliedRegisterCount >= 4, $"两个节点的寄存器都应落地，实际 {result.AppliedRegisterCount}。");
    }

    [TestMethod]
    public async Task MultiEntityBatch_ItemCreatePlusRecurrenceUpdatePlusTimeline_AllMaterialize()
    {
        await using var database = await CreateDatabaseAsync();
        var createdRec = await CreateRecurrenceAsync(database, "r-update");
        var relay = RecurrenceCreateOpCount + 1;

        var batchId = BatchId(520);
        var itemOps = BuildItemCreate("multi-item", 1, originSeqBase: 800);
        var itemOpsWithBatch = itemOps.Ops.Select(op => op with { BatchId = batchId }).ToArray();
        // CR-034 D-1：同 batch 所有 op 必须共享 logical_version（一 domain transaction 一版本）。
        var recOp = ReplicationV2SegmentBuilder.SetOp(OpId(521), "recurrences", "r-update", "enabled", "0", logicalVersion: 1, baseOpId: createdRec.EnabledOpId, originSeq: 850, batchId: batchId);
        var timelineOp = ReplicationV2SegmentBuilder.TimelineAppendOp("multi-item", OpId(522), "同批事件", originSeq: 851);
        var timelineOpWithBatch = timelineOp with { BatchId = batchId };
        var ops = itemOpsWithBatch.Append(recOp).Append(timelineOpWithBatch).ToArray();

        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: relay));

        Assert.AreEqual("新建", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='multi-item'"));
        Assert.AreEqual(0, await ScalarLongAsync(database.Path, "SELECT enabled FROM recurrences WHERE id='r-update'"));
        Assert.AreEqual(1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM timeline WHERE item_id='multi-item'"));
        Assert.AreEqual(1, result.TimelineAddedCount);
        Assert.AreEqual(OpId(521), await EffectiveOpIdAsync(database.Path, "r-update", "enabled", "recurrences"));
    }

    // ─────────────────────────── 纠偏 D 组：四表生命周期矩阵 ───────────────────────────

    [TestMethod]
    public async Task FourTableLifecycle_Matrix()
    {
        foreach (var table in new[] { "items", "recurrences", "progress_nodes", "daily_logs" })
        {
            await using var database = await CreateDatabaseAsync();
            await RunLifecycleMatrixAsync(database, table);
        }
    }

    [TestMethod]
    public async Task RestoreBatch_MixedLogicalVersion_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("rw-item", 1, originSeqBase: 100);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(60), "items", "rw-item", "$entity", "null", kind: "delete", logicalVersion: 2, baseOpId: created.EntityOpId, batchId: BatchId(60), originSeq: 200),
        ], fromRelaySeq: CreateOpCount + 1));

        // CR-034 D-1：同 batch 必须共享 logical_version。restore 批若把 text 降到 lv1 而其余保持 lv3，
        // 属于混版本 batch，由 batch identity guard 以 OperationIdentityConflict 整体拒绝（零写入）。
        // 旧 CR-032 的「恢复批必填字段版本不高于删除态」DVI 场景在有身份规则的合法 batch 下不可达：
        // 字段 lv ≤ delete lv ⟺ $entity 也败给删除态，恢复实体不获胜就不会进入该检查。
        var restoreBatch = BuildItemCreate("rw-item", 3, originSeqBase: 2000);
        var ops = restoreBatch.Ops
            .Select(op => op.Field == "text"
                ? op with { BaseOpId = created.FieldOpIds["text"], LogicalVersion = 1 }
                : op)
            .ToArray();

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: CreateOpCount + 2)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        Assert.AreEqual(1, await CountAsync(database.Path, "tombstones"), "混版本恢复批必须整体回滚。");
    }

    // ─────────────────────────── 纠偏 E 组：计数耗尽 ───────────────────────────

    [TestMethod]
    public async Task CounterExhaustion_AutoincrementCannotFitFirstSeen_ThrowsCounterExhausted()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO sqlite_sequence(name, seq) VALUES('replication_ops', 9223372036854775806)");
        var before = await SnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
            [
                ReplicationV2SegmentBuilder.SetOp(OpId(1), "recurrences", "r1", "enabled", "1", originSeq: 200),
                ReplicationV2SegmentBuilder.SetOp(OpId(2), "recurrences", "r2", "enabled", "1", originSeq: 201),
            ])));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.CounterExhausted, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "计数耗尽必须零写入。");
    }

    [TestMethod]
    public async Task CounterExhaustion_CursorAtInt64Max_ReplayDoesNotOverflow()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "max-item");
        await database.ExecuteAsync(
            "UPDATE replication_peer_cursors SET relay_cursor = 9223372036854775807 WHERE peer_id = 'pc-abcdefgh'");

        // 旧段重放：to <= MaxValue，previousCursor+1 不得溢出。
        var replay = ReplicationV2SegmentBuilder.BuildSegment(created.Ops);
        var result = await ApplyAsync(database, replay);

        Assert.IsTrue(result.Skipped);
        Assert.AreEqual(9223372036854775807L, result.Cursor);
    }

    private static async Task RunLifecycleMatrixAsync(TemporaryV11Database database, string table)
    {
        var id = "lifecycle-1";
        var ordinaryValue = table switch
        {
            "items" => "\"普通\"",
            "recurrences" => "\"weekly:TUE\"",
            "progress_nodes" => "\"跟进中\"",
            "daily_logs" => "\"卷首改\"",
            _ => "\"普通\"",
        };

        // 1) 无行 + 普通字段 → DomainInvariantViolation，零写入。
        var ordinaryOp = OrdinaryOp(table, id, FieldFor(table), ordinaryValue, 200);
        await AssertThrowsDviAsync(database, table, ordinaryOp, 1);
        Assert.AreEqual(0, await RowCountAsync(database.Path, table), $"{table} 无行普通字段不得建行。");

        // 2) 无行 + 完整创建 → 成功。
        await CreateEntityAsync(database, table, id, 1, 100);
        Assert.AreEqual(1, await RowCountAsync(database.Path, table), $"{table} 创建必须落行。");

        // 3) active + 普通字段 → 仅更新指定字段。
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(201), table, id, FieldFor(table), ordinaryValue, logicalVersion: 2, baseOpId: await CreatedFieldOpId(database.Path, table, id), originSeq: 300),
        ], fromRelaySeq: (await RowCountAsync(database.Path, "replication_ops")) + 1));

        // 4) active + delete → 物理规则（items 归档，其余删行）+ 墓碑。
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(202), table, id, "$entity", "null", kind: "delete", logicalVersion: 3, baseOpId: await EntityOpId(database.Path, table, id), originSeq: 301),
        ], fromRelaySeq: (await RowCountAsync(database.Path, "replication_ops")) + 1));
        Assert.AreEqual(1, await CountAsync(database.Path, "tombstones"), $"{table} delete 必须写墓碑。");

        // 5) deleted + 普通字段 → 不复活。
        var blocked = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(203), table, id, FieldFor(table), "\"复活企图\"", logicalVersion: 2, baseOpId: await CreatedFieldOpId(database.Path, table, id), originSeq: 302),
        ], fromRelaySeq: (await RowCountAsync(database.Path, "replication_ops")) + 1));
        Assert.AreEqual(1, blocked.BlockedByDeleteCount, $"{table} deleted 后普通字段必须 blocked。");
        if (table == "items")
        {
            Assert.AreEqual(1, await ScalarLongAsync(database.Path, "SELECT archived FROM items WHERE id='lifecycle-1'"));
        }
        else
        {
            Assert.AreEqual(0, await RowCountAsync(database.Path, table), $"{table} deleted 后普通字段不得复活行。");
        }

        // 6) deleted + 完整显式 restore → 重建。
        await CreateEntityAsync(database, table, id, 4, 2000);
        Assert.AreEqual(0, await CountAsync(database.Path, "tombstones"), $"{table} restore 必须清墓碑。");
        Assert.AreEqual(1, await RowCountAsync(database.Path, table), $"{table} restore 必须重建行。");
    }

    private static async Task AssertThrowsDviAsync(TemporaryV11Database database, string table, ReplicationV2SegmentBuilder.BuildOp op, long from)
    {
        var before = await SnapshotAsync(database.Path);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(new[] { op }, fromRelaySeq: from)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "无行普通字段必须零写入。");
    }

    private static ReplicationV2SegmentBuilder.BuildOp OrdinaryOp(string table, string id, string field, string valueJson, long originSeq) =>
        ReplicationV2SegmentBuilder.SetOp(OpId((int)originSeq), table, id, field, valueJson, originSeq: originSeq);

    private static string FieldFor(string table) => table switch
    {
        "recurrences" => "rule",
        "daily_logs" => "front",
        "progress_nodes" => "status",
        _ => "text",
    };

    private static async Task CreateEntityAsync(TemporaryV11Database database, string table, string id, int lv, int originBase)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var batchId = BatchId(400 + lv * 10);
        switch (table)
        {
            case "items":
                ops.AddRange(BuildItemCreate(id, lv, originSeqBase: originBase).Ops);
                break;
            case "recurrences":
                ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + 1), table, id, "$entity", """{"state":"active"}""", logicalVersion: lv, batchId: batchId, originSeq: originBase));
                foreach (var (field, value, index) in new (string, string, int)[]
                         {
                             ("enabled", "1", 2), ("template", """{"text":"规则"}""", 3), ("rule", "\"weekly:MON\"", 4),
                             ("lead_days", "0", 5), ("next_due", "\"2026-08-17T09:00:00+08:00\"", 6), ("created_at", "\"2026-08-11T08:00:00+08:00\"", 7),
                         })
                {
                    ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + index), table, id, field, value, logicalVersion: lv, batchId: batchId, originSeq: originBase + index));
                }

                break;
            case "progress_nodes":
                ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + 1), table, id, "$entity", """{"state":"active"}""", logicalVersion: lv, batchId: batchId, originSeq: originBase));
                foreach (var (field, value, index) in new (string, string, int)[]
                         {
                             ("sequence", "\"1\"", 2), ("title", "\"节点\"", 3), ("level1", "\"一层\"", 4), ("unit", "\"工区A\"", 5),
                             ("workface", "\"面1\"", 6), ("hierarchy", "\"1\"", 7), ("is_summary", "0", 8), ("is_leaf", "1", 9),
                             ("status", "\"未开始\"", 10), ("planned_start", "\"2026-08-17T09:00:00+08:00\"", 11), ("target_finish", "\"2026-08-24T09:00:00+08:00\"", 12),
                             ("latest_progress", "\"\"", 13), ("actual_finish_date", "\"\"", 14), ("delay_reason", "\"\"", 15), ("impact_assessment", "\"\"", 16),
                             ("recovery_action", "\"\"", 17), ("delay_note", "\"\"", 18), ("needs_report", "0", 19), ("gantt", "\"\"", 20), ("source", "\"manual\"", 21),
                         })
                {
                    ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + index), table, id, field, value, logicalVersion: lv, batchId: batchId, originSeq: originBase + index));
                }

                break;
            case "daily_logs":
                ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + 1), table, id, "$entity", """{"state":"active"}""", logicalVersion: lv, batchId: batchId, originSeq: originBase));
                foreach (var (field, value, index) in new (string, string, int)[]
                         {
                             ("front", "\"卷首\"", 2), ("sections", """{"一":1}""", 3), ("src_mtime", "1.0", 4), ("imported_at", "\"2026-08-11T08:00:00+08:00\"", 5),
                         })
                {
                    ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(lv * 100 + index), table, id, field, value, logicalVersion: lv, batchId: batchId, originSeq: originBase + index));
                }

                break;
        }

        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: (await RowCountAsync(database.Path, "replication_ops")) + 1));
    }

    private static async Task<long> RowCountAsync(string path, string table) =>
        await ScalarLongAsync(path, $"SELECT COUNT(*) FROM {table}");

    private static async Task<string> CreatedFieldOpId(string path, string table, string id)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT op_id FROM replication_field_versions WHERE tbl=$t AND item_id=$i AND field='text' LIMIT 1";
        command.Parameters.AddWithValue("$t", table);
        command.Parameters.AddWithValue("$i", id);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<string> EntityOpId(string path, string table, string id)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT op_id FROM replication_field_versions WHERE tbl=$t AND item_id=$i AND field='$entity' LIMIT 1";
        command.Parameters.AddWithValue("$t", table);
        command.Parameters.AddWithValue("$i", id);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<string> EffectiveOpIdAsync(string path, string itemId, string field, string table = "items")
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT op_id FROM replication_field_versions WHERE tbl=$t AND item_id=$i AND field=$f";
        command.Parameters.AddWithValue("$t", table);
        command.Parameters.AddWithValue("$i", itemId);
        command.Parameters.AddWithValue("$f", field);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<RecurrenceCreate> CreateRecurrenceAsync(TemporaryV11Database database, string id)
    {
        var batchId = BatchId(530);
        var entityOpId = OpId(531);
        var ops = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(entityOpId, "recurrences", id, "$entity", """{"state":"active"}""", batchId: batchId, originSeq: 600),
            ReplicationV2SegmentBuilder.SetOp(OpId(532), "recurrences", id, "enabled", "1", batchId: batchId, originSeq: 601),
            ReplicationV2SegmentBuilder.SetOp(OpId(533), "recurrences", id, "template", """{"text":"周期"}""", batchId: batchId, originSeq: 602),
            ReplicationV2SegmentBuilder.SetOp(OpId(534), "recurrences", id, "rule", "\"weekly:MON\"", batchId: batchId, originSeq: 603),
            ReplicationV2SegmentBuilder.SetOp(OpId(535), "recurrences", id, "lead_days", "0", batchId: batchId, originSeq: 604),
            ReplicationV2SegmentBuilder.SetOp(OpId(536), "recurrences", id, "next_due", "\"2026-08-17T09:00:00+08:00\"", batchId: batchId, originSeq: 605),
            ReplicationV2SegmentBuilder.SetOp(OpId(537), "recurrences", id, "created_at", "\"2026-08-11T08:00:00+08:00\"", batchId: batchId, originSeq: 606),
        };
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: 1));
        return new RecurrenceCreate(entityOpId, OpId(532));
    }

    private sealed record RecurrenceCreate(string EntityOpId, string EnabledOpId);

    private static ReplicationV2SegmentBuilder.BuildOp[] BuildNodeCreate(string id, int lv, string batchId, int originBase, string entityOpId)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp(entityOpId, "progress_nodes", id, "$entity", """{"state":"active"}""", logicalVersion: lv, batchId: batchId, originSeq: originBase),
        };
        var index = 1;
        var fields = new (string Field, string Value)[]
        {
            ("sequence", "\"1\""), ("title", id == "pn-a" ? "\"节点甲\"" : "\"节点乙\""), ("level1", "\"一层\""), ("unit", "\"工区A\""),
            ("workface", "\"面1\""), ("hierarchy", "\"1\""), ("is_summary", "0"), ("is_leaf", "1"),
            ("status", "\"未开始\""), ("planned_start", "\"2026-08-17T09:00:00+08:00\""), ("target_finish", "\"2026-08-24T09:00:00+08:00\""),
            ("latest_progress", "\"\""), ("actual_finish_date", "\"\""), ("delay_reason", "\"\""), ("impact_assessment", "\"\""),
            ("recovery_action", "\"\""), ("delay_note", "\"\""), ("needs_report", "0"), ("gantt", "\"\""), ("source", "\"manual\""),
        };
        foreach (var (field, value) in fields)
        {
            ops.Add(ReplicationV2SegmentBuilder.SetOp(OpId(originBase + index), "progress_nodes", id, field, value, logicalVersion: lv, batchId: batchId, originSeq: originBase + index));
            index++;
        }

        return ops.ToArray();
    }

    private static string BatchId(int n) => $"1000000000000000000000000000{n:D4}";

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

    private static CreatedBatch BuildItemCreate(string itemId, int logicalVersion, string[]? excludeFields = null, int originSeqBase = 100, int? opIdBase = null)
    {
        var excluded = excludeFields?.ToHashSet(StringComparer.Ordinal) ?? [];
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var baseNumber = opIdBase ?? logicalVersion * 100;
        var entityOpId = OpId(baseNumber + 1);
        ops.Add(ReplicationV2SegmentBuilder.SetOp(entityOpId, "items", itemId, "$entity", """{"state":"active"}""", logicalVersion: logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase));
        var fieldIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 2;
        foreach (var field in AllItemFields)
        {
            if (excluded.Contains(field))
            {
                continue;
            }

            var opId = OpId(baseNumber + index);
            fieldIds[field] = opId;
            ops.Add(ReplicationV2SegmentBuilder.SetOp(opId, "items", itemId, field, ItemFieldValue(field), logicalVersion: logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase + index));
            index++;
        }

        return new CreatedBatch(ops.ToArray(), entityOpId, fieldIds);
    }

    private static readonly string[] AllItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static async Task<CreatedBatch> CreateItemAsync(TemporaryV11Database database, string itemId, int logicalVersion = 1)
    {
        var created = BuildItemCreate(itemId, logicalVersion);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops));
        return created;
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
                peerId ?? PeerA,
                generation ?? GenerationA,
                ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
                peerFirstRelaySeq,
                segment,
                DateTimeOffset.Parse("2026-08-11T13:00:00+08:00")));
    }

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<string> EffectiveTextAsync(string path, string itemId, string field = "text")
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.value_json FROM replication_field_versions fv
            JOIN replication_ops o ON o.op_id = fv.op_id
            WHERE fv.tbl='items' AND fv.item_id=$id AND fv.field=$field
            """;
        command.Parameters.AddWithValue("$id", itemId);
        command.Parameters.AddWithValue("$field", field);
        var value = Convert.ToString(await command.ExecuteScalarAsync());
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        using var document = JsonDocument.Parse(value);
        return document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString()! : value;
    }

    private static async Task<CursorRow> ReadCursorAsync(string path, string peerId)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT endpoint_generation, relay_cursor, protocol_version FROM replication_peer_cursors WHERE peer_id=$peerId";
        command.Parameters.AddWithValue("$peerId", peerId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("游标不存在。");
        }

        return new CursorRow(reader.GetString(0), reader.GetInt64(1), reader.GetString(2));
    }

    private sealed record CursorRow(string EndpointGeneration, long RelayCursor, string ProtocolVersion);

    private static async Task<List<OpRow>> ReadOpsAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT relay_seq, op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at FROM replication_ops ORDER BY relay_seq";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<OpRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new OpRow(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetInt64(10), reader.GetString(11), reader.GetString(12)));
        }

        return rows;
    }

    private sealed record OpRow(
        long RelaySeq, string OpId, string OriginDeviceId, long OriginSeq, string BatchId,
        string Tbl, string ItemId, string Field, string Kind, string ValueJson, long LogicalVersion,
        string BaseOpId, string CreatedAt);

    private static async Task<List<string>> ReadAuditResultsAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT result FROM edit_log WHERE source='c2c-v2' ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var results = new List<string>();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetString(0));
        }

        return results;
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

    private static async Task<List<long>> SnapshotAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var counts = new List<long>();
        foreach (var table in new[] { "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log", "replication_ops", "replication_field_versions", "replication_peer_cursors", "tombstones" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            counts.Add(Convert.ToInt64(await command.ExecuteScalarAsync()));
        }

        return counts;
    }

    // ─────────────────────────── 冲突持久化（CR-033 阶段 B）───────────────────────────

    private static async Task<List<long>> ConflictSnapshotAsync(string path)
    {
        var snapshot = await SnapshotAsync(path);
        snapshot.Add(await CountAsync(path, "sync_conflicts"));
        return snapshot;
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

    private static string ComputeConflictId(string table, string itemId, string field, string opAId, string opBId)
    {
        var ordered = new[] { opAId, opBId }.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var payload = string.Join("\n", table, itemId, field, ordered[0], ordered[1]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private sealed record ConflictRow(
        string ConflictId, string Table, string ItemId, string Field, string DetectedAt,
        string OpAId, string OpAValueJson, long OpALogicalVersion, string OpAOriginDeviceId,
        string OpBId, string OpBValueJson, long OpBLogicalVersion, string OpBOriginDeviceId,
        string WinnerOpId, string LoserOpId, string Status, string Resolution,
        string ResolutionOpId, string ResolutionNote, string ResolvedAt);

    [TestMethod]
    public async Task ConflictPersistence_ABAndBAInputOrders_YieldSameNormalizedRow()
    {
        var expectedId = ComputeConflictId("items", "x", "owner", OpId(1), OpId(2));

        await using var databaseA = await CreateDatabaseAsync();
        var createdA = await CreateItemAsync(databaseA, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: createdA.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: createdA.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        await ApplyAsync(databaseA, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(databaseA, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));

        await using var databaseB = await CreateDatabaseAsync();
        var createdB = await CreateItemAsync(databaseB, "x");
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(databaseB, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 2));

        Assert.AreEqual(1L, await CountAsync(databaseA.Path, "sync_conflicts"));
        Assert.AreEqual(1L, await CountAsync(databaseB.Path, "sync_conflicts"));
        var rowA = await ReadConflictAsync(databaseA.Path, expectedId);
        var rowB = await ReadConflictAsync(databaseB.Path, expectedId);
        Assert.AreEqual(OpId(1), rowA.OpAId, "op_a_id 必须是 ordinal 较小者。");
        Assert.AreEqual(OpId(2), rowA.OpBId);
        Assert.AreEqual(rowA.ConflictId, rowB.ConflictId);
        Assert.AreEqual(rowA.OpAId, rowB.OpAId);
        Assert.AreEqual(rowA.OpBId, rowB.OpBId);
        Assert.AreEqual(rowA.WinnerOpId, rowB.WinnerOpId);
        Assert.AreEqual(rowA.LoserOpId, rowB.LoserOpId);
        Assert.AreEqual(rowA.OpAValueJson, rowB.OpAValueJson);
        Assert.AreEqual(rowA.OpBValueJson, rowB.OpBValueJson);
        Assert.AreEqual("open", rowA.Status);
        Assert.AreEqual("", rowA.Resolution);
        Assert.AreEqual("", rowA.ResolutionOpId);
        Assert.AreEqual("", rowA.ResolvedAt);
    }

    [TestMethod]
    public async Task ConflictPersistence_SamePairRepeatedAndSecondPeer_StaysOneRow()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        var detectedAt = (await ReadConflictAsync(database.Path, ComputeConflictId("items", "x", "owner", OpId(1), OpId(2)))).DetectedAt;

        for (var i = 0; i < 10; i++)
        {
            await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        }

        Assert.AreEqual(1L, await CountAsync(database.Path, "sync_conflicts"), "同 pair 重放 10 次不得新增行。");
        Assert.AreEqual(detectedAt, (await ReadConflictAsync(database.Path, ComputeConflictId("items", "x", "owner", OpId(1), OpId(2)))).DetectedAt, "不得改写首次 detected_at。");

        // 同一 pair 经第二 peer 身份投递：cursor 从 0 起步，逐段消费后仍只一行。
        var replayCreate = ReplicationV2SegmentBuilder.BuildSegment(created.Ops, deviceId: PeerB, generation: GenerationB);
        await ApplyAsync(database, replayCreate, peerId: PeerB, generation: GenerationB);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1, deviceId: PeerB, generation: GenerationB), peerId: PeerB, generation: GenerationB);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2, deviceId: PeerB, generation: GenerationB), peerId: PeerB, generation: GenerationB);
        Assert.AreEqual(1L, await CountAsync(database.Path, "sync_conflicts"), "第二 peer 重放同一 pair 不得新增行。");
    }

    [TestMethod]
    public async Task ConflictPersistence_ResolvedAndDismissedRows_AreNotReopened()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        var conflictId = ComputeConflictId("items", "x", "owner", OpId(1), OpId(2));

        await database.ExecuteAsync(
            "UPDATE sync_conflicts SET status='resolved', resolution='keep_winner', resolved_at='2026-08-11T14:00:00.000+08:00' WHERE conflict_id=$id",
            ("$id", conflictId));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        var resolvedRow = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("resolved", resolvedRow.Status, "resolved 行不得被同 pair 重开。");
        Assert.AreEqual("keep_winner", resolvedRow.Resolution);

        await database.ExecuteAsync(
            "UPDATE sync_conflicts SET status='dismissed', resolution='', resolved_at='2026-08-11T15:00:00.000+08:00' WHERE conflict_id=$id",
            ("$id", conflictId));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        var dismissedRow = await ReadConflictAsync(database.Path, conflictId);
        Assert.AreEqual("dismissed", dismissedRow.Status, "dismissed 行不得被同 pair 重开。");
        Assert.AreEqual(1L, await CountAsync(database.Path, "sync_conflicts"));
    }

    [TestMethod]
    public async Task ConflictPersistence_LwwAndClosedState_PreserveBothPayloads()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2));
        var lwwRow = await ReadConflictAsync(database.Path, ComputeConflictId("items", "x", "owner", OpId(1), OpId(2)));
        var storedA = await ScalarTextAsync(database.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + OpId(1) + "'");
        var storedB = await ScalarTextAsync(database.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + OpId(2) + "'");
        Assert.AreEqual(storedA, lwwRow.OpAValueJson, "冲突行载荷必须与 replication_ops 一致。");
        Assert.AreEqual(storedB, lwwRow.OpBValueJson);
        Assert.AreEqual(5L, lwwRow.OpALogicalVersion);
        Assert.AreEqual(4L, lwwRow.OpBLogicalVersion);
        Assert.AreEqual("pc-abcdefgh", lwwRow.OpAOriginDeviceId);
        Assert.AreEqual(OpId(1), lwwRow.WinnerOpId);
        Assert.AreEqual(OpId(2), lwwRow.LoserOpId);

        // closed_state：闭环分支（低全序）对抗未闭环分支（高全序），闭环必须保留败方证据。
        await using var closedDatabase = await CreateDatabaseAsync();
        var createdClosed = await CreateItemAsync(closedDatabase, "closed-item");
        var closeOps = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(OpId(70), "items", "closed-item", "status", "\"已闭环\"", logicalVersion: 2, baseOpId: createdClosed.FieldOpIds["status"], originSeq: 300, batchId: BatchId(70)),
            ReplicationV2SegmentBuilder.SetOp(OpId(72), "items", "closed-item", "result", "\"验收通过\"", logicalVersion: 2, baseOpId: createdClosed.FieldOpIds["result"], originSeq: 302, batchId: BatchId(70)),
            ReplicationV2SegmentBuilder.SetOp(OpId(73), "items", "closed-item", "closed_at", "\"2026-08-11T10:00:00+08:00\"", logicalVersion: 2, baseOpId: createdClosed.FieldOpIds["closed_at"], originSeq: 303, batchId: BatchId(70)),
            ReplicationV2SegmentBuilder.SetOp(OpId(74), "items", "closed-item", "closed_by", "\"pc-abcdefgh\"", logicalVersion: 2, baseOpId: createdClosed.FieldOpIds["closed_by"], originSeq: 304, batchId: BatchId(70)),
        };
        await ApplyAsync(closedDatabase, ReplicationV2SegmentBuilder.BuildSegment(closeOps, fromRelaySeq: CreateOpCount + 1));
        var openB = ReplicationV2SegmentBuilder.SetOp(OpId(71), "items", "closed-item", "status", "\"处理中\"", logicalVersion: 9, baseOpId: createdClosed.FieldOpIds["status"], originSeq: 301, batchId: BatchId(71));
        var resultB = await ApplyAsync(closedDatabase, ReplicationV2SegmentBuilder.BuildSegment([openB], fromRelaySeq: CreateOpCount + 5));
        Assert.AreEqual(1, resultB.Conflicts.Count);
        Assert.AreEqual("closed_state", resultB.Conflicts[0].Reason);
        var closedRow = await ReadConflictAsync(closedDatabase.Path, ComputeConflictId("items", "closed-item", "status", OpId(70), OpId(71)));
        var storedClosed = await ScalarTextAsync(closedDatabase.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + OpId(70) + "'");
        var storedOpen = await ScalarTextAsync(closedDatabase.Path, "SELECT value_json FROM replication_ops WHERE op_id='" + OpId(71) + "'");
        Assert.AreEqual(storedClosed, closedRow.OpAValueJson, "closed_state 冲突行必须保留双方准确载荷。");
        Assert.AreEqual(storedOpen, closedRow.OpBValueJson);
        Assert.AreEqual(OpId(70), closedRow.WinnerOpId, "closed_state 规则下闭环分支胜出。");
        Assert.AreEqual("open", closedRow.Status);
    }

    [TestMethod]
    public async Task ConflictPersistence_ConflictInsertFailure_RollsBackAllSurfaces()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_conflict BEFORE INSERT ON sync_conflicts BEGIN SELECT RAISE(ABORT,'injected'); END");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        var before = await ConflictSnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a, b], fromRelaySeq: CreateOpCount + 1)));

        CollectionAssert.AreEqual(before, await ConflictSnapshotAsync(database.Path), "冲突插入失败必须使业务/审计/ops/field_versions/游标/冲突六面完全回滚。");
        StringAssert.Contains(exception.Message, "injected");
    }

    [TestMethod]
    public async Task ConflictPersistence_CursorWriteAfterConflict_RollsBackAllSurfaces()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_cursor BEFORE UPDATE OF relay_cursor ON replication_peer_cursors WHEN NEW.peer_id='pc-abcdefgh' BEGIN SELECT RAISE(ABORT,'injected'); END");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        var before = await ConflictSnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a, b], fromRelaySeq: CreateOpCount + 1)));

        CollectionAssert.AreEqual(before, await ConflictSnapshotAsync(database.Path), "冲突后游标写失败必须六面完全回滚。");
        StringAssert.Contains(exception.Message, "injected");
    }

    [TestMethod]
    public async Task ConflictPersistence_NoFalseConflicts_ForSuccessorStaleAndDifferentField()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");

        // 顺序后继：b.base=a 已在库 → 应用，不冲突。
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 2, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 3, baseOpId: OpId(1), originSeq: 201, batchId: BatchId(2));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a, b], fromRelaySeq: CreateOpCount + 1));

        // stale 祖先：a 重放 → retained_stale，不冲突。
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1));

        // 不同字段：不同寄存器，不冲突。
        var c = ReplicationV2SegmentBuilder.SetOp(OpId(3), "items", "x", "priority", "\"督办\"", logicalVersion: 2, baseOpId: created.FieldOpIds["priority"], originSeq: 202, batchId: BatchId(3));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([c], fromRelaySeq: CreateOpCount + 3));

        Assert.AreEqual(0L, await CountAsync(database.Path, "sync_conflicts"), "后继/stale/异字段均不得产生假冲突。");
    }

    [TestMethod]
    public async Task ConflictPersistence_TamperedExistingPayload_IsRejectedAndRollsBack()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "x");
        var a = ReplicationV2SegmentBuilder.SetOp(OpId(1), "items", "x", "owner", "\"甲\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 200, batchId: BatchId(1));
        var b = ReplicationV2SegmentBuilder.SetOp(OpId(2), "items", "x", "owner", "\"乙\"", logicalVersion: 4, baseOpId: created.FieldOpIds["owner"], originSeq: 201, batchId: BatchId(2));
        var conflictId = ComputeConflictId("items", "x", "owner", OpId(1), OpId(2));

        // 预置已存在冲突行（模拟恢复/对拍遗留），op_a_value_json 被篡改，ID/winner/loser 保持不变。
        await database.ExecuteAsync(
            """
            INSERT INTO sync_conflicts(conflict_id, tbl, item_id, field, detected_at,
              op_a_id, op_a_value_json, op_a_logical_version, op_a_origin_device_id,
              op_b_id, op_b_value_json, op_b_logical_version, op_b_origin_device_id,
              winner_op_id, loser_op_id, status)
            VALUES($id, 'items', 'x', 'owner', '2026-08-11T13:00:00.000+08:00',
              $opA, '"被篡改"', 5, 'pc-abcdefgh',
              $opB, '"乙"', 4, 'pc-abcdefgh',
              $opA, $opB, 'open')
            """,
            ("$id", conflictId),
            ("$opA", OpId(1)),
            ("$opB", OpId(2)));

        // 第二 peer 首见投递同一 pair：b 段分类并发时触发已存在行完整核对。
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(created.Ops, deviceId: PeerB, generation: GenerationB), peerId: PeerB, generation: GenerationB);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([a], fromRelaySeq: CreateOpCount + 1, deviceId: PeerB, generation: GenerationB), peerId: PeerB, generation: GenerationB);
        var before = await ConflictSnapshotAsync(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([b], fromRelaySeq: CreateOpCount + 2, deviceId: PeerB, generation: GenerationB), peerId: PeerB, generation: GenerationB));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await ConflictSnapshotAsync(database.Path), "载荷不一致必须使游标/业务/冲突行快照完全不变。");
        Assert.AreEqual("\"被篡改\"", (await ReadConflictAsync(database.Path, conflictId)).OpAValueJson, "失败不得改写冲突行。");
    }
}
