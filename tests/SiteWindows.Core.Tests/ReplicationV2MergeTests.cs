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
        Assert.AreEqual("1.6", await ScalarTextAsync(database.Path, "SELECT v FROM meta WHERE k='schema_version'"));
        Assert.AreEqual("shadow", await ScalarTextAsync(database.Path, "SELECT v FROM meta WHERE k='replication_v2_mode'"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sync_conflicts'"));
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

    private static CreatedBatch BuildItemCreate(string itemId, int logicalVersion, string[]? excludeFields = null, int originSeqBase = 100)
    {
        var excluded = excludeFields?.ToHashSet(StringComparer.Ordinal) ?? [];
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var entityOpId = OpId(logicalVersion * 100 + 1);
        ops.Add(ReplicationV2SegmentBuilder.SetOp(entityOpId, "items", itemId, "$entity", """{"state":"active"}""", logicalVersion: logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase));
        var fieldIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 2;
        foreach (var field in AllItemFields)
        {
            if (excluded.Contains(field))
            {
                continue;
            }

            var opId = OpId(logicalVersion * 100 + index);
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
}
