using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-034 阶段 B：完整 replacement batch 的跨操作结构验证 helper 与写门前安全门。</summary>
[TestClass]
public sealed class ReplicationV2GenerationTests
{
    private const string Generation = "e0000000000000000000000000000005";

    public TestContext TestContext { get; set; } = null!;

    private static IReadOnlyList<ValidatedV2Operation> ValidateOps(
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops,
        long firstRelaySeq = 1) =>
        ops.Select((op, index) => ReplicationV2SegmentBuilder.Validated(op, firstRelaySeq + index)).ToArray();

    private static void AssertViolation(IReadOnlyList<ValidatedV2Operation> ops, string label)
    {
        var exception = Assert.ThrowsException<ReplicationV2ApplyException>(() =>
            ReplicationV2GenerationBatch.Validate(ops));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code, label);
    }

    // ─────────────────────────── 写门前临时安全门（阶段 D 前） ───────────────────────────

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    /// <summary>全表逐行快照：按首列排序读取全部行值，拒绝只比 count 的弱断言。</summary>
    private static async Task<List<string>> SnapshotAsync(string path)
    {
        var rows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        foreach (var table in new[]
        {
            "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log",
            "replication_ops", "replication_field_versions", "replication_peer_cursors",
            "tombstones", "sync_conflicts", "meta",
        })
        {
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

                rows.Add(table + ":" + string.Join("|", values));
            }
        }

        return rows;
    }

    [TestMethod]
    public async Task ApplySegment_IncompleteMarkerBatch_IsDomainInvariantViolationWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(batch.FindIndex(op => op.ItemId == "n1" && op.Field == "title"));
        var segment = ReplicationV2SegmentBuilder.BuildSegment(batch);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path)
                .ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "残缺 marker batch 必须零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_AnchorOnlySegmentWithoutCurrentMarker_AppliesAsLegacy()
    {
        // D-3a：无 current marker 时，含 plan_generation_id/set 锚的普通 batch 不再整段拒绝，
        // 完全走 CR-032 legacy 路径：全部 applied，节点行/20 字段物化，但物理 generation 留空。
        await using var database = await CreateDatabaseAsync();
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(
                Generation, ["n1"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field)));
        batch.RemoveAt(0);

        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(batch));

        Assert.AreEqual(batch.Count, result.InsertedOperationCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual("title-值", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"), "legacy 物化 20 字段。");
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "legacy 不写物理 generation。");
        await AssertNodeFvsAsync(database, batch, "n1");
        Assert.AreEqual(batch.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_WhenMarkerFieldVersionIsMissing_SelfDisablesBarrierAndUsesLegacyPath()
    {
        await using var database = await CreateDatabaseAsync();
        var orphanMarker = MarkerOp(
            OpId(900),
            $$"""{"plan_generation_id":"{{Generation}}","node_ids":[]}""",
            ReplicationV2SegmentBuilder.NewBatchId()) with { OriginDeviceId = "pc-orphan01" };
        await InsertOpsAsync(database, orphanMarker);
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(0);

        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(batch));

        Assert.AreEqual(0L, await ScalarLongAsync(
            database.Path,
            "SELECT COUNT(*) FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='$plan' AND field='$generation'"));
        Assert.AreEqual(batch.Count, result.InsertedOperationCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log WHERE result='applied'"));
        Assert.AreEqual(batch.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public void UndeclaredDollarItem_EntityDelete_IsViolation()
    {
        // 除唯一 $plan marker 外，任何 node item ID 都不得以 $ 开头（含未声明 delete）。
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, []));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "$ghost",
            "$entity",
            "delete",
            "null",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "undeclared $ item delete");
    }

    [TestMethod]
    public void DeclaredDollarNodeId_IsViolation()
    {
        // codec 已拒 $ 前缀声明 ID；helper 自身仍需防御。
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            new(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "progress_nodes",
                "$plan",
                "$generation",
                "replace_generation",
                $$"""{"plan_generation_id":"{{Generation}}","node_ids":["$n1"]}""",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        };

        AssertViolation(ValidateOps(batch), "declared $ node id");
    }

    [TestMethod]
    public async Task ApplySegment_UndeclaredDollarItemDelete_IsDomainInvariantViolationWithZeroWrites()
    {
        // 必须由 helper 判定 DVI，而不是被临时安全门降级成 UnsupportedOperation。
        await using var database = await CreateDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, []));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "$ghost",
            "$entity",
            "delete",
            "null",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));
        var segment = ReplicationV2SegmentBuilder.BuildSegment(batch);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path)
                .ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "$ 前缀 delete 必须 DVI 且零写入。");
    }

    [TestMethod]
    public async Task ReplacementBatchOps_CustomDeviceId_IsParsedAndPersistedByMergeService()
    {
        await using var database = await CreateDatabaseAsync();
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation,
            ["n1", "n2"],
            extraDeleteNodes: ["old1"],
            deviceId: "pc-custom01");
        var segment = ReplicationV2SegmentBuilder.BuildSegment(ops, deviceId: "pc-custom01");
        var request = new ReplicationV2ApplyRequest(
            "pc-custom01",
            ReplicationV2SegmentBuilder.Generation,
            ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
            1,
            segment,
            DateTimeOffset.Parse("2026-08-11T13:00:00+08:00"));

        var result = await new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path)
            .ApplySegmentAsync(request);

        Assert.AreEqual(ops.Count, result.InsertedOperationCount);
        Assert.AreEqual(1, ops.Select(op => op.OriginDeviceId).Distinct().Count(), "marker/节点/删除项必须共用同一 device。");
        Assert.AreEqual("pc-custom01", ops[0].OriginDeviceId);
        Assert.AreEqual(
            "pc-custom01",
            await ScalarTextAsync(database.Path, "SELECT origin_device_id FROM replication_ops ORDER BY relay_seq LIMIT 1"));
        Assert.AreEqual(
            1L,
            await ScalarLongAsync(database.Path, "SELECT COUNT(DISTINCT origin_device_id) FROM replication_ops"));
    }

    [TestMethod]
    public void CompleteReplacementBatch_ReturnsMarkerGenerationAndNodeSet()
    {
        var ops = ValidateOps(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2", "n3"]));

        var result = ReplicationV2GenerationBatch.Validate(ops);

        Assert.AreEqual(Generation, result.Generation);
        CollectionAssert.AreEqual(new[] { "n1", "n2", "n3" }, result.NodeIds.ToArray());
    }

    [TestMethod]
    public void EmptyPlan_OnlyMarker_IsValid()
    {
        var ops = ValidateOps(ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, []));

        var result = ReplicationV2GenerationBatch.Validate(ops);

        Assert.AreEqual(Generation, result.Generation);
        Assert.AreEqual(0, result.NodeIds.Count);
    }

    [TestMethod]
    public void BatchWithDeclaredNodesPlusExtraDeletes_IsValid()
    {
        var ops = ValidateOps(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"], extraDeleteNodes: ["old1"]));

        var result = ReplicationV2GenerationBatch.Validate(ops);

        CollectionAssert.AreEqual(new[] { "n1" }, result.NodeIds.ToArray());
    }

    [TestMethod]
    public void CreateBatchWithoutMarker_IsViolation()
    {
        // 普通本代 create batch 可以有 plan_generation_id/set 而无 marker：全局 codec 不得误判，
        // 但 replacement batch helper 只由候选 replacement batch 调用方显式调用，缺 marker 必须拒绝。
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(0);

        AssertViolation(ValidateOps(batch), "missing marker");
    }

    [TestMethod]
    public void DoubleMarker_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.Add(ReplicationV2SegmentBuilder.MarkerOp(Generation, ["n1"], batchId: batch[0].BatchId));

        AssertViolation(ValidateOps(batch), "double marker");
    }

    [TestMethod]
    public void MixedOtherTable_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.Add(ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            "items",
            "i",
            "text",
            "\"x\"",
            batchId: batch[0].BatchId));

        AssertViolation(ValidateOps(batch), "mixed table");
    }

    [TestMethod]
    public void IdentityMismatch_AnyField_IsViolation()
    {
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]);
        var marker = ops[0];

        var differentBatch = ops.Select(op => ReferenceEquals(op, marker) ? op : op with { BatchId = "f0000000000000000000000000000006" }).ToList();
        AssertViolation(ValidateOps(differentBatch), "batch_id mismatch");

        var differentOrigin = ops.Select(op => ReferenceEquals(op, marker) ? op : op with { OriginDeviceId = "pc-zzzzzzzz" }).ToList();
        AssertViolation(ValidateOps(differentOrigin), "origin_device_id mismatch");

        var differentVersion = ops.Select(op => ReferenceEquals(op, marker) ? op : op with { LogicalVersion = 7 }).ToList();
        AssertViolation(ValidateOps(differentVersion), "logical_version mismatch");

        var differentCreatedAt = ops.Select(op => ReferenceEquals(op, marker) ? op : op with { CreatedAt = "2026-08-11T09:00:00.000+08:00" }).ToList();
        AssertViolation(ValidateOps(differentCreatedAt), "created_at mismatch");
    }

    [TestMethod]
    public void DeclaredNodeMissingEntity_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(1);

        AssertViolation(ValidateOps(batch), "missing $entity");
    }

    [TestMethod]
    public void DeclaredNodeDoubleEntitySet_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "$entity",
            "set",
            """{"state":"active"}""",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "double $entity/set");
    }

    [TestMethod]
    public void DeclaredNodeEntityDelete_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch[1] = new ReplicationV2SegmentBuilder.BuildOp(
            batch[1].OpId,
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "$entity",
            "delete",
            "null",
            marker.LogicalVersion,
            "",
            marker.CreatedAt);

        AssertViolation(ValidateOps(batch), "declared node $entity/delete");
    }

    [TestMethod]
    public void DeclaredNodeMissingOneOfTwentyOneFields_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(batch.FindIndex(op => op.ItemId == "n1" && op.Field == "title"));

        AssertViolation(ValidateOps(batch), "missing one of 21 fields");
    }

    [TestMethod]
    public void DeclaredNodeDuplicateField_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "title",
            "set",
            "\"重复\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "duplicate field");
    }

    [TestMethod]
    public void DeclaredNodeExtraField_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "extra_field",
            "set",
            "\"x\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "extra field");
    }

    [TestMethod]
    public void DeclaredNodeFieldKindNotSet_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch[2] = new ReplicationV2SegmentBuilder.BuildOp(
            batch[2].OpId,
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "plan_generation_id",
            "delete",
            "null",
            marker.LogicalVersion,
            "",
            marker.CreatedAt);

        AssertViolation(ValidateOps(batch), "declared field kind not set");
    }

    [TestMethod]
    public void GenerationMismatch_AnchorNotEqualMarker_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch[2] = new ReplicationV2SegmentBuilder.BuildOp(
            batch[2].OpId,
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "n1",
            "plan_generation_id",
            "set",
            "\"f0000000000000000000000000000006\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt);

        AssertViolation(ValidateOps(batch), "generation mismatch");
    }

    [TestMethod]
    public void UndeclaredNodeOrdinaryField_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "ghost",
            "title",
            "set",
            "\"x\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "undeclared ordinary op");
    }

    [TestMethod]
    public void UndeclaredNodeEntitySet_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "ghost",
            "$entity",
            "set",
            """{"state":"active"}""",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "undeclared $entity/set");
    }

    [TestMethod]
    public void UndeclaredNodeEntityDeleteNonNull_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "ghost",
            "$entity",
            "delete",
            "\"x\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "undeclared $entity/delete non-null");
    }

    [TestMethod]
    public void DuplicateRegister_TwoEntityDeletesForSameUndeclaredNode_IsViolation()
    {
        // 同一 batch 内任何 (tbl,item_id,field) 寄存器必须唯一：声明集合外允许的 $entity/delete 也一样。
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"], extraDeleteNodes: ["old1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "old1",
            "$entity",
            "delete",
            "null",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "duplicate undeclared $entity/delete register");
    }

    [TestMethod]
    public void ExtraOpOnMarkerItem_IsViolation()
    {
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        var marker = batch[0];
        batch.Add(new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            marker.OriginDeviceId,
            0,
            marker.BatchId,
            "progress_nodes",
            "$plan",
            "title",
            "set",
            "\"x\"",
            marker.LogicalVersion,
            "",
            marker.CreatedAt));

        AssertViolation(ValidateOps(batch), "extra op on $plan");
    }

    [TestMethod]
    public void EmptyOperationList_IsViolation()
    {
        AssertViolation(ValidateOps([]), "empty batch");
    }

    [TestMethod]
    public void Codec_AcceptsCreateBatchWithGenerationAnchorsButNoMarker()
    {
        // 普通本代 create batch：有 plan_generation_id/set 锚、无 marker，全局 codec 必须放行。
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]));
        batch.RemoveAt(0);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(batch);

        ReplicationV2SegmentCodec.Validate(
            segment,
            ReplicationV2SegmentBuilder.DeviceId,
            ReplicationV2SegmentBuilder.Generation,
            ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
            1);
    }

    // ─────────────────────────── 阶段 D-1：batch identity guard ───────────────────────────

    private const string GenerationOther = "f0000000000000000000000000000006";

    private static readonly string[] AllNodeFields =
        ReplicationV2SegmentBuilder.AllNodeFields;

    private static string OpId(int n) => $"0000000000000000000000000000{n:D4}";

    private static async Task<ReplicationV2ApplyResult> ApplyAsync(
        TemporaryV11Database database,
        byte[] segment,
        long peerFirstRelaySeq = 1,
        string? peerId = null,
        string? generation = null)
    {
        var service = new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path);
        return await service.ApplySegmentAsync(
            new ReplicationV2ApplyRequest(
                peerId ?? ReplicationV2SegmentBuilder.DeviceId,
                generation ?? ReplicationV2SegmentBuilder.Generation,
                ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
                peerFirstRelaySeq,
                segment,
                DateTimeOffset.Parse("2026-08-11T13:00:00+08:00")));
    }

    /// <summary>构造完整 progress_nodes create batch：$entity + 设计 31 的 20 个物理复制字段。</summary>
    private static IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> NodeCreateOps(
        string batchId,
        string nodeId,
        long logicalVersion = 1,
        string originDeviceId = "pc-abcdefgh",
        string createdAt = "2026-08-11T12:34:56.789+08:00")
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            new(
                ReplicationV2SegmentBuilder.NewOpId(),
                originDeviceId,
                0,
                batchId,
                "progress_nodes",
                nodeId,
                "$entity",
                "set",
                """{"state":"active"}""",
                logicalVersion,
                "",
                createdAt),
        };
        foreach (var field in AllNodeFields)
        {
            ops.Add(new(
                ReplicationV2SegmentBuilder.NewOpId(),
                originDeviceId,
                0,
                batchId,
                "progress_nodes",
                nodeId,
                field,
                "set",
                ReplicationV2SegmentBuilder.NodeFieldValue(field),
                logicalVersion,
                "",
                createdAt));
        }

        return ops;
    }

    [TestMethod]
    public async Task ApplySegment_BatchMixedOriginDevice_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var ops = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1").ToList();
        ops[1] = ops[1] with { OriginDeviceId = "pc-zzzzzzzz" };

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "同 batch 混来源必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_BatchMixedLogicalVersion_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var ops = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1").ToList();
        ops[1] = ops[1] with { LogicalVersion = 5 };

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "同 batch 混逻辑版本必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_BatchMixedCreatedAt_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var ops = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1").ToList();
        ops[1] = ops[1] with { CreatedAt = "2026-08-11T09:00:00.000+08:00" };

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "同 batch 混事务时间必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_StoredBatchReusedWithDifferentOriginDevice_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var create = NodeCreateOps(batchId, "n1");
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(create));
        var before = await SnapshotAsync(database.Path);

        var reuse = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"", originSeq: 5000, batchId: batchId)
                with { OriginDeviceId = "pc-zzzzzzzz" },
        };
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(reuse, fromRelaySeq: create.Count + 1)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "已存 batch 换来源必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_StoredBatchReusedWithDifferentLogicalVersion_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var create = NodeCreateOps(batchId, "n1");
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(create));
        var before = await SnapshotAsync(database.Path);

        var reuse = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"", originSeq: 5000, batchId: batchId)
                with { LogicalVersion = 5 },
        };
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(reuse, fromRelaySeq: create.Count + 1)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "已存 batch 换逻辑版本必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_StoredBatchReusedWithDifferentCreatedAt_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var create = NodeCreateOps(batchId, "n1");
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(create));
        var before = await SnapshotAsync(database.Path);

        var reuse = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"", originSeq: 5000, batchId: batchId)
                with { CreatedAt = "2026-08-11T09:00:00.000+08:00" },
        };
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(reuse, fromRelaySeq: create.Count + 1)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "已存 batch 换事务时间必须 OIC 且零写入。");
    }

    [TestMethod]
    public async Task ApplySegment_DuplicateBatchSameIdentity_IsNotRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
            NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1"));
        await ApplyAsync(database, segment);

        var result = await ApplyAsync(database, segment);

        Assert.IsTrue(result.Skipped);
        Assert.AreEqual(0, result.InsertedOperationCount);
    }

    [TestMethod]
    public async Task ApplySegment_RestartBatchSameIdentity_IsNotRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var create = NodeCreateOps(batchId, "n1");
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(create));

        var statusBase = create.Single(op => op.Field == "status").OpId;
        var restart = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"",
                logicalVersion: 1, baseOpId: statusBase, originSeq: 5000, batchId: batchId),
        };
        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(restart, fromRelaySeq: create.Count + 1));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(0, result.Conflicts.Count, "同 batch 同身份 restart 不得被误拒。");
    }

    // ─────────────────────────── 阶段 D-1：operation generation resolver ───────────────────────────

    private static async Task InsertOpsAsync(TemporaryV11Database database, params ReplicationV2SegmentBuilder.BuildOp[] ops)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        for (var index = 0; index < ops.Length; index++)
        {
            var op = ops[index];
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO replication_ops(
                  op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field,
                  kind, value_json, logical_version, base_op_id, created_at)
                VALUES($opId, $originDeviceId, $originSeq, $batchId, $table, $itemId, $field,
                  $kind, $valueJson, $logicalVersion, $baseOpId, $createdAt)
                """;
            command.Parameters.AddWithValue("$opId", op.OpId);
            command.Parameters.AddWithValue("$originDeviceId", op.OriginDeviceId);
            command.Parameters.AddWithValue("$originSeq", op.OriginSeq > 0 ? op.OriginSeq : index + 1);
            command.Parameters.AddWithValue("$batchId", op.BatchId);
            command.Parameters.AddWithValue("$table", op.Table);
            command.Parameters.AddWithValue("$itemId", op.ItemId);
            command.Parameters.AddWithValue("$field", op.Field);
            command.Parameters.AddWithValue("$kind", op.Kind);
            command.Parameters.AddWithValue("$valueJson", op.ValueJson);
            command.Parameters.AddWithValue("$logicalVersion", op.LogicalVersion);
            command.Parameters.AddWithValue("$baseOpId", op.BaseOpId);
            command.Parameters.AddWithValue("$createdAt", op.CreatedAt);
            await command.ExecuteNonQueryAsync();
        }

        transaction.Commit();
    }

    private static async Task<string?> ResolveAsync(TemporaryV11Database database, ReplicationV2SegmentBuilder.BuildOp op)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        return await SqliteReplicationV2GenerationResolver.ResolveOperationGenerationAsync(
            connection, transaction, ReplicationV2SegmentBuilder.Validated(op, 1), CancellationToken.None);
    }

    private static async Task AssertResolveThrowsAsync(TemporaryV11Database database, ReplicationV2SegmentBuilder.BuildOp op)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            SqliteReplicationV2GenerationResolver.ResolveOperationGenerationAsync(
                connection, transaction, ReplicationV2SegmentBuilder.Validated(op, 1), CancellationToken.None));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_AnchorOpItself_ReturnsItsOwnGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", Generation, opId: OpId(1));

        await InsertOpsAsync(database, anchor);

        Assert.AreEqual(Generation, await ResolveAsync(database, anchor));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_SameBatchSiblingAnchor_ReturnsGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId);
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", Generation, opId: OpId(2), batchId: batchId);

        await InsertOpsAsync(database, title, anchor);

        Assert.AreEqual(Generation, await ResolveAsync(database, title));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_TransitiveAncestor_TwoHops_ReturnsGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var batchA = ReplicationV2SegmentBuilder.NewBatchId();
        var batchB = ReplicationV2SegmentBuilder.NewBatchId();
        var batchC = ReplicationV2SegmentBuilder.NewBatchId();
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", Generation, opId: OpId(1), logicalVersion: 1, batchId: batchA);
        var first = ReplicationV2SegmentBuilder.SetOp(OpId(2), "progress_nodes", "n1", "title", "\"甲\"", logicalVersion: 1, batchId: batchA);
        var second = ReplicationV2SegmentBuilder.SetOp(OpId(3), "progress_nodes", "n1", "title", "\"乙\"", logicalVersion: 2, baseOpId: OpId(2), batchId: batchB);
        var third = ReplicationV2SegmentBuilder.SetOp(OpId(4), "progress_nodes", "n1", "title", "\"丙\"", logicalVersion: 3, baseOpId: OpId(3), batchId: batchC);

        await InsertOpsAsync(database, anchor, first, second, third);

        Assert.AreEqual(Generation, await ResolveAsync(database, third));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_RelayedPeerOriginalIdentity_ReturnsSameGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId)
            with { OriginDeviceId = "pc-origin-01" };
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", Generation, opId: OpId(2), batchId: batchId)
            with { OriginDeviceId = "pc-origin-01" };

        await InsertOpsAsync(database, title, anchor);

        Assert.AreEqual(Generation, await ResolveAsync(database, title));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_EmptyBase_ReturnsNull()
    {
        await using var database = await CreateDatabaseAsync();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"");

        await InsertOpsAsync(database, title);

        Assert.IsNull(await ResolveAsync(database, title));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_MissingAncestor_ReturnsNull()
    {
        await using var database = await CreateDatabaseAsync();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", baseOpId: "ghost-ancestor");

        await InsertOpsAsync(database, title);

        Assert.IsNull(await ResolveAsync(database, title));
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_CycleInAncestry_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchA = ReplicationV2SegmentBuilder.NewBatchId();
        var batchB = ReplicationV2SegmentBuilder.NewBatchId();
        var opA = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", logicalVersion: 2, baseOpId: OpId(2), batchId: batchA);
        var opB = ReplicationV2SegmentBuilder.SetOp(OpId(2), "progress_nodes", "n1", "title", "\"乙\"", logicalVersion: 1, baseOpId: OpId(1), batchId: batchB);

        await InsertOpsAsync(database, opA, opB);

        await AssertResolveThrowsAsync(database, opA);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_CrossRegisterAncestor_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchA = ReplicationV2SegmentBuilder.NewBatchId();
        var batchB = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", baseOpId: OpId(2), batchId: batchA);
        var status = ReplicationV2SegmentBuilder.SetOp(OpId(2), "progress_nodes", "n1", "status", "\"未开始\"", batchId: batchB);

        await InsertOpsAsync(database, title, status);

        await AssertResolveThrowsAsync(database, title);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_MultipleAnchorsSameItem_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId);
        var anchor1 = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", Generation, opId: OpId(2), batchId: batchId);
        var anchor2 = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", GenerationOther, opId: OpId(3), batchId: batchId);

        await InsertOpsAsync(database, title, anchor1, anchor2);

        await AssertResolveThrowsAsync(database, title);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_IllegalStoredAnchor_UppercaseHex_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId);
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", "ABCDEF0123456789abcdef0123456789", opId: OpId(2), batchId: batchId);

        await InsertOpsAsync(database, title, anchor);

        await AssertResolveThrowsAsync(database, title);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_IllegalStoredAnchor_NonString_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId);
        var anchor = ReplicationV2SegmentBuilder.SetOp(
            OpId(2), "progress_nodes", "n1", "plan_generation_id", "123", batchId: batchId);

        await InsertOpsAsync(database, title, anchor);

        await AssertResolveThrowsAsync(database, title);
    }

    [TestMethod]
    public async Task ResolveOperationGeneration_BatchIdentityMismatch_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var title = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", batchId: batchId);
        var status = ReplicationV2SegmentBuilder.SetOp(OpId(2), "progress_nodes", "n1", "status", "\"未开始\"", batchId: batchId)
            with { OriginDeviceId = "pc-other" };

        await InsertOpsAsync(database, title, status);

        await AssertResolveThrowsAsync(database, title);
    }

    // ─────────────────────────── 阶段 D-1：当前 generation reader ───────────────────────────

    private static ReplicationV2SegmentBuilder.BuildOp MarkerOp(string opId, string payloadJson, string batchId) =>
        new(
            opId,
            ReplicationV2SegmentBuilder.DeviceId,
            0,
            batchId,
            "progress_nodes",
            "$plan",
            "$generation",
            "replace_generation",
            payloadJson,
            1,
            "",
            "2026-08-11T12:34:56.789+08:00");

    private static async Task SeedFieldVersionAsync(TemporaryV11Database database, string opId)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO replication_field_versions(tbl, item_id, field, logical_version, origin_device_id, op_id)
            VALUES('progress_nodes', '$plan', '$generation', 1, $origin, $opId)
            """;
        command.Parameters.AddWithValue("$origin", ReplicationV2SegmentBuilder.DeviceId);
        command.Parameters.AddWithValue("$opId", opId);
        await command.ExecuteNonQueryAsync();
        transaction.Commit();
    }

    private static async Task<string?> ReadCurrentGenerationAsync(TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        return await SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
            connection, transaction, CancellationToken.None);
    }

    private static async Task AssertReadCurrentGenerationThrowsAsync(
        TemporaryV11Database database,
        ReplicationV2ApplyErrorCode expectedCode = ReplicationV2ApplyErrorCode.OperationIdentityConflict)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
                connection, transaction, CancellationToken.None));
        Assert.AreEqual(expectedCode, exception.Code);
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_NoFieldVersion_ReturnsNull()
    {
        await using var database = await CreateDatabaseAsync();

        Assert.IsNull(await ReadCurrentGenerationAsync(database));
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_ValidMarker_ReturnsGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(OpId(1), $$"""{"plan_generation_id":"{{Generation}}","node_ids":[]}""", ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        Assert.AreEqual(Generation, await ReadCurrentGenerationAsync(database));
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_MissingMarkerOp_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();

        await SeedFieldVersionAsync(database, "ghost-marker");

        await AssertReadCurrentGenerationThrowsAsync(database);
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_WrongTupleKind_ThrowsOperationIdentityConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var ordinary = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"");

        await InsertOpsAsync(database, ordinary);
        await SeedFieldVersionAsync(database, ordinary.OpId);

        await AssertReadCurrentGenerationThrowsAsync(database);
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_IllegalMarkerPayload_PreservesCodecUnsupportedOperationCode()
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(OpId(1), """{"plan_generation_id":"123","node_ids":[]}""", ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
                connection, transaction, CancellationToken.None));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.UnsupportedOperation, exception.Code);
    }

    // ───────────────────── 阶段 D-1 设计复核 Finding 1：marker payload 严格校验 ─────────────────────

    [TestMethod]
    public async Task ReadCurrentGeneration_MissingNodeIds_ThrowsUnsupportedOperation()
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(OpId(1), $$"""{"plan_generation_id":"{{Generation}}"}""", ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        await AssertReadCurrentGenerationThrowsAsync(database, ReplicationV2ApplyErrorCode.UnsupportedOperation);
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_ExtraProperty_ThrowsUnsupportedOperation()
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(OpId(1), $$"""{"plan_generation_id":"{{Generation}}","node_ids":[],"extra":1}""", ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        await AssertReadCurrentGenerationThrowsAsync(database, ReplicationV2ApplyErrorCode.UnsupportedOperation);
    }

    [TestMethod]
    public async Task ReadCurrentGeneration_DuplicateGenerationProperty_ThrowsUnsupportedOperation()
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(
            OpId(1),
            $$"""{"plan_generation_id":"{{Generation}}","plan_generation_id":"{{GenerationOther}}","node_ids":[]}""",
            ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        await AssertReadCurrentGenerationThrowsAsync(database, ReplicationV2ApplyErrorCode.UnsupportedOperation);
    }

    [DataTestMethod]
    [DataRow("""{"plan_generation_id":"e0000000000000000000000000000005","node_ids":["n1","n1"]}""", "duplicate node id")]
    [DataRow("""{"plan_generation_id":"e0000000000000000000000000000005","node_ids":["$n1"]}""", "dollar node id")]
    [DataRow("""{"plan_generation_id":"e0000000000000000000000000000005","node_ids":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}""", "oversized node id")]
    public async Task ReadCurrentGeneration_IllegalNodeIds_ThrowsUnsupportedOperation(string payloadJson, string label)
    {
        await using var database = await CreateDatabaseAsync();
        var marker = MarkerOp(OpId(1), payloadJson, ReplicationV2SegmentBuilder.NewBatchId());

        await InsertOpsAsync(database, marker);
        await SeedFieldVersionAsync(database, marker.OpId);

        await AssertReadCurrentGenerationThrowsAsync(database, ReplicationV2ApplyErrorCode.UnsupportedOperation);
    }

    // ──────────────── 阶段 D-1 设计复核 Finding 2：replay 路径也必须过 DB batch identity guard ────────────────

    [TestMethod]
    public async Task ApplySegment_ReplayWithPollutedBatchIdentity_IsOperationIdentityConflictWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var create = NodeCreateOps(batchId, "n1");
        var segment = ReplicationV2SegmentBuilder.BuildSegment(create);
        await ApplyAsync(database, segment);

        // 污染：库内插入同 batch_id、但身份三元组不同的额外 row（模拟既有损坏状态）。
        var polluted = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"x\"", originSeq: 9000, batchId: batchId)
            with { OriginDeviceId = "pc-other" };
        await InsertOpsAsync(database, polluted);
        var before = await SnapshotAsync(database.Path);

        // replay 原 segment：to=21 <= previousCursor=21，必须仍被 DB batch guard 拒绝。
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "replay 遇污染 batch 必须 OIC 且零写入。");
    }

    // ─────────────────────── 阶段 D-2：完整 marker batch 的原子 winner/loser replacement ───────────────────────

    private const string GenerationSuccessor = "b0000000000000000000000000000002";
    private const string GenerationLowTuple = "f0000000000000000000000000000006";
    private const string GenerationHighTuple = "a0000000000000000000000000000001";
    private const string DeviceLowTuple = "pc-aaaaaaaa";
    private const string DeviceHighTuple = "pc-zzzzzzzz";
    private const string MarkerCreatedAt = "2026-08-11T12:34:56.789+08:00";

    private static string ExpectedNodeFieldValue(string field, string suffix = "") => field switch
    {
        "is_summary" or "is_leaf" or "needs_report" => suffix.Length == 0 ? "1" : "2",
        "gantt" or "source" => $$"""{"sample":"{{field}}{{suffix}}"}""",
        _ => field + "-值" + suffix,
    };

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task<long> ScalarLongAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> TableRowsAsync(string path, string table)
    {
        var rows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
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

            rows.Add(string.Join("|", values));
        }

        return rows;
    }

    /// <summary>当前已落库 op 数：作为下个 segment 的 from_relay_seq 与 origin_seq 基址。</summary>
    private static async Task<long> StoredOpCountAsync(TemporaryV11Database database) =>
        await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops");

    private static async Task<byte[]> BuildSegmentNextAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops)
    {
        var count = await StoredOpCountAsync(database);
        var sequenced = ops.Select((op, index) => op with { OriginSeq = count + index + 1 }).ToArray();
        return ReplicationV2SegmentBuilder.BuildSegment(sequenced, fromRelaySeq: count + 1);
    }

    private static async Task SeedLegacyNodeAsync(TemporaryV11Database database, string nodeId)
    {
        var ops = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), nodeId);
        await ApplyAsync(database, await BuildSegmentNextAsync(database, ops));
    }

    /// <summary>apply 一个完整 marker batch（默认可区分字段样本），返回 (全部 ops, marker op id)。</summary>
    private static async Task<(IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> Ops, string MarkerOpId)> ApplyGenerationBatchAsync(
        TemporaryV11Database database,
        string generation,
        IReadOnlyList<string> nodeIds,
        string? deviceId = null,
        long logicalVersion = 1,
        IReadOnlyList<string>? extraDeleteNodes = null,
        string markerBaseOpId = "",
        string sampleSuffix = "")
    {
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            generation,
            nodeIds,
            deviceId: deviceId,
            logicalVersion: logicalVersion,
            extraDeleteNodes: extraDeleteNodes,
            markerBaseOpId: markerBaseOpId,
            nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field, sampleSuffix));
        var marker = ops.First(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal));
        await ApplyAsync(database, await BuildSegmentNextAsync(database, ops));
        return (ops, marker.OpId);
    }

    private static async Task<string> EffectiveOpIdAsync(string path, string itemId, string field)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT op_id FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id=$i AND field=$f";
        command.Parameters.AddWithValue("$i", itemId);
        command.Parameters.AddWithValue("$f", field);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task AssertNodeFvsAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops,
        string nodeId)
    {
        foreach (var op in ops.Where(op => string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)))
        {
            Assert.AreEqual(op.OpId, await EffectiveOpIdAsync(database.Path, nodeId, op.Field), $"FV {nodeId}.{op.Field}");
        }
    }

    private static async Task<Dictionary<string, string>> ReadNodeRowAsync(string path, string nodeId)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM progress_nodes WHERE id=$id";
        command.Parameters.AddWithValue("$id", nodeId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync(), $"node {nodeId} 行必须存在。");
        for (var index = 0; index < reader.FieldCount; index++)
        {
            result[reader.GetName(index)] = Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
        }

        return result;
    }

    private static async Task AssertDeclaredNodeAsync(
        TemporaryV11Database database,
        string nodeId,
        string generation,
        string sampleSuffix = "")
    {
        var row = await ReadNodeRowAsync(database.Path, nodeId);
        Assert.AreEqual(generation, row["plan_generation_id"], $"{nodeId} 物理 plan_generation_id");
        foreach (var field in AllNodeFields)
        {
            Assert.AreEqual(ExpectedNodeFieldValue(field, sampleSuffix), row[field], $"{nodeId}.{field} 逐值");
        }
    }

    private static async Task<string> TombstoneTextAsync(string path, string id, string column)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {column} FROM tombstones WHERE tbl='progress_nodes' AND id=$id";
        command.Parameters.AddWithValue("$id", id);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    [TestMethod]
    public async Task ApplySegment_FirstGenerationWinner_ReplacesAndCleansReceiverOnlyNodes()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedLegacyNodeAsync(database, "n1");
        await SeedLegacyNodeAsync(database, "rx-a");
        await SeedLegacyNodeAsync(database, "rx-b");
        await database.ExecuteAsync(
            "UPDATE progress_nodes SET locked=1, locked_at=$at, locked_by=$by WHERE id='n1'",
            ("$at", "2026-08-11T09:00:00+08:00"),
            ("$by", "pc-local"));
        var legacyOpCount = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");

        var (ops, markerOpId) = await ApplyGenerationBatchAsync(database, Generation, ["n1", "n2"]);

        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id NOT IN ('n1','n2')"), "receiver-only 行必须删除。");
        await AssertDeclaredNodeAsync(database, "n1", Generation);
        await AssertDeclaredNodeAsync(database, "n2", Generation);

        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT locked FROM progress_nodes WHERE id='n1'"), "既有行 locked 保留。");
        Assert.AreEqual("2026-08-11T09:00:00+08:00", await ScalarTextAsync(database.Path, "SELECT locked_at FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual("pc-local", await ScalarTextAsync(database.Path, "SELECT locked_by FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT locked FROM progress_nodes WHERE id='n2'"), "新行 locked 默认。");
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT locked_at FROM progress_nodes WHERE id='n2'"));
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT locked_by FROM progress_nodes WHERE id='n2'"));

        foreach (var id in new[] { "rx-a", "rx-b" })
        {
            Assert.AreEqual(0L, await ScalarLongAsync(database.Path, $"SELECT COUNT(*) FROM progress_nodes WHERE id='{id}'"));
            Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, id, "deleted_at"), $"{id} tombstone deleted_at 用 marker created_at。");
            Assert.AreEqual(ReplicationV2SegmentBuilder.DeviceId, await TombstoneTextAsync(database.Path, id, "by_device"), $"{id} tombstone by_device 用 marker origin。");
        }

        Assert.AreEqual(legacyOpCount + ops.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops"), "只落 wire ops，不得伪造 op。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops WHERE tbl='progress_nodes' AND kind='delete'"), "receiver-only 删除不得伪造成 op。");

        Assert.AreEqual(markerOpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), "marker FV 指向 marker op。");
        await AssertNodeFvsAsync(database, ops, "n1");
        await AssertNodeFvsAsync(database, ops, "n2");

        Assert.AreEqual(auditBefore + ops.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "每个首见 op 审计一行。");
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='$plan' AND field='$generation'"));
        Assert.AreEqual(legacyOpCount + ops.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 推进到段尾。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task ApplySegment_EmptyPlanWinner_ClearsAllNodesAndTombstonesWithMarkerIdentity()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedLegacyNodeAsync(database, "rx-a");
        await SeedLegacyNodeAsync(database, "rx-b");
        var nodeFvBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id<>'$plan'");

        var (ops, markerOpId) = await ApplyGenerationBatchAsync(database, Generation, []);

        Assert.AreEqual(1, ops.Count, "空计划 batch 只有 marker。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "空计划必须清空全部节点。");
        foreach (var id in new[] { "rx-a", "rx-b" })
        {
            Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, id, "deleted_at"), $"{id} tombstone deleted_at 用 marker created_at。");
            Assert.AreEqual(ReplicationV2SegmentBuilder.DeviceId, await TombstoneTextAsync(database.Path, id, "by_device"), $"{id} tombstone by_device 用 marker origin。");
        }

        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops WHERE tbl='progress_nodes' AND kind='delete'"), "不得伪造删除 op。");
        Assert.AreEqual(markerOpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), "只有 marker FV 前进。");
        Assert.AreEqual(nodeFvBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id<>'$plan'"), "旧节点 FV 证据保留。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task ApplySegment_SecondGenerationSuccessor_FullyReplacesFirstGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var (firstOps, firstMarkerOpId) = await ApplyGenerationBatchAsync(database, Generation, ["n1", "n2"]);

        var (secondOps, secondMarkerOpId) = await ApplyGenerationBatchAsync(
            database, GenerationSuccessor, ["n1", "n3"], logicalVersion: 2, markerBaseOpId: firstMarkerOpId, sampleSuffix: "2");

        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id NOT IN ('n1','n3')"));
        await AssertDeclaredNodeAsync(database, "n1", GenerationSuccessor, "2");
        await AssertDeclaredNodeAsync(database, "n3", GenerationSuccessor, "2");
        Assert.AreEqual(GenerationSuccessor, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "同 ID 节点物理 generation 覆盖为二代。");

        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "旧节点清理。");
        Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, "n2", "deleted_at"));
        Assert.AreEqual(ReplicationV2SegmentBuilder.DeviceId, await TombstoneTextAsync(database.Path, "n2", "by_device"));

        Assert.AreEqual(secondMarkerOpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), "marker FV 指向二代 marker。");
        await AssertNodeFvsAsync(database, secondOps, "n1");
        await AssertNodeFvsAsync(database, secondOps, "n3");
        Assert.AreEqual(
            secondOps.Single(op => op.ItemId == "n1" && op.Field == "title").OpId,
            await EffectiveOpIdAsync(database.Path, "n1", "title"),
            "同 ID 的 FV 必须覆盖为二代 op。");

        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "successor 不算并发，无冲突。");
    }

    [TestMethod]
    public async Task ApplySegment_DuplicateRestartSecondPeerRelay_NoRedundantMaterialization()
    {
        await using var database = await CreateDatabaseAsync();
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2"]);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(ops);
        var opCount = ops.Count;

        var first = await ApplyAsync(database, segment);
        Assert.AreEqual(opCount, first.InsertedOperationCount);
        var opsStoredBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var rowsBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes");
        var fvBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions");

        var replay = await ApplyAsync(database, segment);
        Assert.IsTrue(replay.Skipped, "同 peer replay 必须 skipped。");
        Assert.AreEqual(opCount, replay.DuplicateOperationCount);

        var relayed = ReplicationV2SegmentBuilder.BuildSegment(
            ops, deviceId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
        var secondPeer = await ApplyAsync(database, relayed, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
        Assert.AreEqual(opCount, secondPeer.DuplicateOperationCount);
        Assert.AreEqual(0, secondPeer.InsertedOperationCount);
        Assert.AreEqual(0, secondPeer.Conflicts.Count);
        Assert.AreEqual(opsStoredBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops"), "第二 peer 不得重复落 op。");
        Assert.AreEqual(auditBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "第二 peer 不得重复审计。");
        Assert.AreEqual(rowsBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "不得重复物化。");
        Assert.AreEqual(fvBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions"), "不得重复 FV。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual(opCount, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-ijklmnop'"), "第二 peer cursor 正确推进。");
    }

    [TestMethod]
    public async Task ApplySegment_DuplicateMarkerWithFirstSeenSibling_CountsEverySiblingAsRetainedStale()
    {
        await using var database = await CreateDatabaseAsync();
        var original = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, []).Single();
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment([original]));
        var firstSeenSibling = new ReplicationV2SegmentBuilder.BuildOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            original.OriginDeviceId,
            2,
            original.BatchId,
            "progress_nodes",
            "old-node",
            "$entity",
            "delete",
            "null",
            original.LogicalVersion,
            "",
            original.CreatedAt);
        var replayWithSibling = ReplicationV2SegmentBuilder.BuildSegment(
            [original, firstSeenSibling],
            fromRelaySeq: 2);

        var result = await ApplyAsync(database, replayWithSibling);

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.DuplicateOperationCount);
        Assert.AreEqual(1, result.RetainedStaleCount);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops"));
        Assert.AreEqual(
            "retained_stale",
            await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE item_id='old-node' AND field='$entity'"));
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(3L, await ScalarLongAsync(
            database.Path,
            "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_CursorWriteFailure_RollsBackWholeSnapshotAndRetrySucceeds()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_cursor BEFORE INSERT ON replication_peer_cursors BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1"]);

        await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops)));
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "cursor 末写失败必须回滚全部表面。");
        Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));

        await database.ExecuteAsync("DROP TRIGGER fail_cursor");
        var retry = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(ops));
        Assert.AreEqual(ops.Count, retry.InsertedOperationCount, "去掉触发器后重试成功。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        Assert.AreEqual(ops.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_StaleAncestorInSameSegment_IsRetainedWithZeroDomainChange()
    {
        await using var database = await CreateDatabaseAsync();
        // 同一 segment：二代 batch 在前（首胜），一代 batch 在后——current 的 base 链可达一代 marker → retained_stale。
        var firstOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2"]);
        var firstMarkerOpId = firstOps.First(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal)).OpId;
        var secondOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            GenerationSuccessor, ["n3"], logicalVersion: 2, markerBaseOpId: firstMarkerOpId);
        var combined = secondOps.Concat(firstOps).ToArray();

        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(combined));

        Assert.AreEqual(combined.Length, result.InsertedOperationCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "只有二代节点物化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('n1','n2')"), "一代节点不得物化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones"), "loser 不得写 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "ancestor 败不算并发冲突。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id='$plan'"), "只有二代 marker FV。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id IN ('n1','n2')"), "一代节点无 FV 推进。");
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='$plan' AND field='$generation' ORDER BY id DESC LIMIT 1"), "迟到一代 marker 记 retained_stale。");
        Assert.AreEqual(auditBefore + combined.Length, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(combined.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_LosingConcurrentGeneration_RetainsAllAndEmitsSingleGenerationConflict()
    {
        await using var database = await CreateDatabaseAsync();
        // 先物化高 tuple（device 靠后）：current。
        var (currentOps, _) = await ApplyGenerationBatchAsync(database, GenerationHighTuple, ["n3"], deviceId: DeviceHighTuple);
        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");

        // 迟到低 tuple（device 靠前）→ 真并发 loser。
        var (loserOps, loserMarkerOpId) = await ApplyGenerationBatchAsync(database, GenerationLowTuple, ["n1", "n2"], deviceId: DeviceLowTuple);

        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "loser 不得改 domain 行。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "loser 不得改 tombstone。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "loser 不得推进 FV。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "真并发只 1 条 $generation 冲突。");
        Assert.AreEqual("progress_nodes", await ScalarTextAsync(database.Path, "SELECT tbl FROM sync_conflicts"));
        Assert.AreEqual("$plan", await ScalarTextAsync(database.Path, "SELECT item_id FROM sync_conflicts"));
        Assert.AreEqual("$generation", await ScalarTextAsync(database.Path, "SELECT field FROM sync_conflicts"));
        Assert.AreEqual(loserMarkerOpId, await ScalarTextAsync(database.Path, "SELECT loser_op_id FROM sync_conflicts"));
        Assert.AreEqual(auditBefore + loserOps.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "loser 全部 ops 落审计。");
        Assert.AreEqual("conflict_loser", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='$plan' AND field='$generation' ORDER BY id DESC LIMIT 1"), "loser marker 记 conflict_loser。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('n1','n2')"), "loser 节点不得物化。");
    }

    [TestMethod]
    public async Task ApplySegment_LateConcurrentWinner_HigherTupleFullyReplaces()
    {
        await using var database = await CreateDatabaseAsync();
        // 低 tuple（device 靠前）先生物化；generation 字符串故意高于 winner，证明绝不按字符串比较。
        var (lowOps, lowMarkerOpId) = await ApplyGenerationBatchAsync(database, GenerationLowTuple, ["n1", "n2"], deviceId: DeviceLowTuple);

        var (highOps, highMarkerOpId) = await ApplyGenerationBatchAsync(database, GenerationHighTuple, ["n1", "n3"], deviceId: DeviceHighTuple);

        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "最终 node set 属高 tuple。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id NOT IN ('n1','n3')"));
        await AssertDeclaredNodeAsync(database, "n1", GenerationHighTuple);
        await AssertDeclaredNodeAsync(database, "n3", GenerationHighTuple);
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "低 tuple 独有节点被清。");
        Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, "n2", "deleted_at"), "n2 tombstone 用高 tuple marker 身份。");
        Assert.AreEqual(DeviceHighTuple, await TombstoneTextAsync(database.Path, "n2", "by_device"));

        Assert.AreEqual(highMarkerOpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), "marker FV 属高 tuple。");
        await AssertNodeFvsAsync(database, highOps, "n1");
        await AssertNodeFvsAsync(database, highOps, "n3");

        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "只 1 条 generation 冲突。");
        Assert.AreEqual(highMarkerOpId, await ScalarTextAsync(database.Path, "SELECT winner_op_id FROM sync_conflicts"));
        Assert.AreEqual(lowMarkerOpId, await ScalarTextAsync(database.Path, "SELECT loser_op_id FROM sync_conflicts"));
        Assert.AreEqual("conflict_winner", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='$plan' AND field='$generation' ORDER BY id DESC LIMIT 1"), "后到 winner marker 记 conflict_winner。");
        Assert.IsTrue(string.CompareOrdinal(GenerationHighTuple, GenerationLowTuple) < 0, "winner generation 字典序必须低于 loser，证明未按字符串比较。");
    }

    [TestMethod]
    public async Task ApplySegment_ExplicitDeleteAndReceiverOnlyDelete_TombstonedWithMarkerIdentity()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedLegacyNodeAsync(database, "old1");
        await SeedLegacyNodeAsync(database, "rx-only");
        var fvBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id IN ('old1','rx-only')");
        var legacyOpCount = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops");
        var legacyOpsForRxOnly = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops WHERE item_id='rx-only'");

        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"], extraDeleteNodes: ["old1"]);

        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('old1','rx-only')"));
        foreach (var id in new[] { "old1", "rx-only" })
        {
            Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, id, "deleted_at"), $"{id} 用 marker created_at。");
            Assert.AreEqual(ReplicationV2SegmentBuilder.DeviceId, await TombstoneTextAsync(database.Path, id, "by_device"), $"{id} 用 marker origin。");
        }

        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops WHERE item_id='old1' AND field='$entity' AND kind='delete'"), "显式 delete 是 wire op。");
        Assert.AreEqual(legacyOpsForRxOnly, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops WHERE item_id='rx-only'"), "receiver-only 删除不得新增假 op。");
        Assert.AreEqual(legacyOpCount + ops.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops"), "只落 wire ops。");
        Assert.AreEqual(fvBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id IN ('old1','rx-only')"), "删除节点不新增 FV。");
    }

    [TestMethod]
    public async Task ApplySegment_AfterCurrentMarker_OrdinaryUpdateWithUnknownGeneration_IsRetainedWithOpsAuditCursorOnly()
    {
        // D-3a：current 已建立时，空 base（unknown generation）普通 update 不再 UnsupportedOperation，
        // 而是 barrier 直接 RetainedStale：ops/audit/cursor 前进，domain/tombstone/FV 逐值不变、无冲突。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1", "n2"]);
        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var update = new[]
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"", logicalVersion: 2),
        };
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, update));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='status' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "审计前进一行。");
        Assert.AreEqual(storedBefore + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_AfterCurrentMarker_OrdinaryCreateAndDeleteWithUnknownGeneration_AreRetained()
    {
        // D-3a：current 已建立时，unknown generation 的普通 create 与 $entity/delete 全部 retained：
        // 不物化行、不删行、不写 tombstone、不推进 FV、无冲突，仅 ops/audit/cursor 前进。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1", "n2"]);
        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var create = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "ghost");
        var createResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, create));
        Assert.AreEqual(create.Count, createResult.InsertedOperationCount);
        Assert.AreEqual(create.Count, createResult.RetainedStaleCount);
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='ghost'"), "unknown create 不得物化行。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='ghost'"), "unknown create 不得写 tombstone。");

        var delete = new[]
        {
            ReplicationV2SegmentBuilder.EntityDeleteOp("progress_nodes", "n1", logicalVersion: 2),
        };
        var storedAfterCreate = await StoredOpCountAsync(database);
        var deleteResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, delete));
        Assert.AreEqual(1, deleteResult.InsertedOperationCount);
        Assert.AreEqual(1, deleteResult.RetainedStaleCount);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('n1','n2')"), "unknown delete 不得删行。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones"), "unknown delete 不得写 tombstone。");

        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual(auditBefore + create.Count + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "全部首见 op 落审计。");
        Assert.AreEqual(storedAfterCreate + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_AfterCurrentMarker_AnchorOnlySameGenerationBatch_AppliesAsEligible()
    {
        // D-3b：current 已建立时，同代 sibling 锚 batch（$entity + plan_generation_id + 20 字段、无 marker）
        // 每个 op 经 D-1 resolver 精确归属 current → eligible → 原 LWW/entity 规则物化，
        // 物理 plan_generation_id 必须写 current、FV 指向锚 op（D-3b 完整 create 语义）。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var storedBefore = await StoredOpCountAsync(database);
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");

        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(
                Generation, ["n2"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field)));
        batch.RemoveAt(0);
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, batch));

        Assert.AreEqual(batch.Count, result.InsertedOperationCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "同代锚 create 物化新行。");
        Assert.AreEqual("title-值", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n2'"));
        Assert.AreEqual(Generation, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n2'"), "D-3b 同代 create 物理 generation 必须写 current。");
        await AssertNodeFvsAsync(database, batch, "n2");
        Assert.AreEqual(auditBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(storedBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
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

    private static IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ItemCreateOps(string itemId)
    {
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "items", itemId, "$entity", """{"state":"active"}""", batchId: batchId),
        };
        foreach (var field in AllItemFields)
        {
            ops.Add(ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "items", itemId, field, ItemFieldValue(field), batchId: batchId));
        }

        return ops;
    }

    [TestMethod]
    public async Task ApplySegment_AfterCurrentMarker_OtherTableSegment_StillApplies()
    {
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var ops = ItemCreateOps("i9");
        var storedBefore = await StoredOpCountAsync(database);

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, ops));

        Assert.AreEqual(ops.Count, result.InsertedOperationCount);
        Assert.AreEqual("新建", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='i9'"), "其他表合法 segment 仍可用。");
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='i9' AND field='text'"));
        Assert.AreEqual(storedBefore + ops.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 推进到段尾。");
    }

    [TestMethod]
    public async Task ApplySegment_MixedMarkerAndOrdinaryProgressBatch_AppliesMarkerWinnerThenRetainsOrdinary()
    {
        // D-3a：安全门收窄为只验证 marker batch 结构后，混合 segment 不再整段拒绝。
        // 按批顺序处理：marker batch 首胜建立 current，随后普通 batch 必须看到新 current → retained。
        await using var database = await CreateDatabaseAsync();
        var markerBatch = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation, ["n1"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var ordinary = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(),
            "progress_nodes",
            "n1",
            "status",
            "\"跟进中\"",
            logicalVersion: 2,
            batchId: ReplicationV2SegmentBuilder.NewBatchId());
        var mixed = markerBatch.Concat(new[] { ordinary }).ToArray();

        var result = await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(mixed));

        Assert.AreEqual(mixed.Length, result.InsertedOperationCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "marker winner 物化。");
        await AssertDeclaredNodeAsync(database, "n1", Generation);
        Assert.AreEqual("status-值", await ScalarTextAsync(database.Path, "SELECT status FROM progress_nodes WHERE id='n1'"), "ordinary update retained 不得改写。");
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='status' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "首代 winner 非并发，无冲突。");
        Assert.AreEqual(mixed.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 推进到段尾。");
    }

    // ───────────────────── 阶段 D-3a：普通 progress_nodes 操作的代际 barrier ─────────────────────

    private static string NodeOpId(IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops, string nodeId, string field) =>
        ops.Single(op =>
            string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)
            && string.Equals(op.Field, field, StringComparison.Ordinal)).OpId;

    [TestMethod]
    public async Task ApplySegment_DirectBaseSameGenerationTitleUpdate_AppliesWithPhysicalFvAuditCursor()
    {
        await using var database = await CreateDatabaseAsync();
        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var titleBase = NodeOpId(ops, "n1", "title");
        var storedBefore = await StoredOpCountAsync(database);
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var update = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"直接更新\"", logicalVersion: 2, baseOpId: titleBase);

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { update }));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.AppliedRegisterCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count, "同代 successor 无冲突。");
        Assert.AreEqual("直接更新", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"), "physical title 更新。");
        Assert.AreEqual(update.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"), "FV 指向新 op。");
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(storedBefore + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_TransitiveTwoHopSameGenerationUpdate_AppliesAndThirdPartyRelayMatches()
    {
        await using var database = await CreateDatabaseAsync();
        var (firstOps, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var titleBase = NodeOpId(firstOps, "n1", "title");

        var hop1 = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"乙\"", logicalVersion: 2, baseOpId: titleBase);
        var result1 = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { hop1 }));
        Assert.AreEqual(1, result1.InsertedOperationCount);
        Assert.AreEqual(0, result1.Conflicts.Count);
        Assert.AreEqual("乙", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(hop1.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"));

        var hop2OriginSeq = await StoredOpCountAsync(database) + 1;
        var hop2 = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"丙\"", logicalVersion: 3, baseOpId: hop1.OpId);
        var result2 = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { hop2 }));
        Assert.AreEqual(1, result2.InsertedOperationCount);
        Assert.AreEqual(0, result2.Conflicts.Count);
        Assert.AreEqual("丙", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(hop2.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"));

        // 同一原 op 经第三方 peer relay：原身份不变（origin_seq 相同），duplicate 且结果一致。
        // 新 peer 首段必须从 relay_seq=1 开始；op 的 origin_seq 与已存行一致才判 identical。
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var relayed = ReplicationV2SegmentBuilder.BuildSegment(
            new[] { hop2 with { OriginSeq = hop2OriginSeq } },
            fromRelaySeq: 1,
            deviceId: "pc-ijklmnop",
            generation: "d0000000000000000000000000000004");
        var peerResult = await ApplyAsync(database, relayed, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");

        Assert.AreEqual(0, peerResult.InsertedOperationCount);
        Assert.AreEqual(1, peerResult.DuplicateOperationCount);
        Assert.AreEqual(0, peerResult.Conflicts.Count);
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "relay 不得重复物化/FV。");
        Assert.AreEqual(auditBefore, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "relay 不得重复审计。");
        Assert.AreEqual(hop2.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"), "relay 后 FV 结果一致。");
        Assert.AreEqual("丙", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-ijklmnop'"), "第三方 peer cursor 正确。");
    }

    [TestMethod]
    public async Task ApplySegment_SameGenerationDifferentFieldsCoexistAndSameFieldKeepsOriginalLww()
    {
        await using var database = await CreateDatabaseAsync();
        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var titleBase = NodeOpId(ops, "n1", "title");
        var statusBase = NodeOpId(ops, "n1", "status");
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();

        // 同代不同字段共存（同一事务 batch）。
        var title1 = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"标题一\"", logicalVersion: 2, baseOpId: titleBase, batchId: batchId);
        var status1 = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"", logicalVersion: 2, baseOpId: statusBase, batchId: batchId);
        var coexist = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { title1, status1 }));
        Assert.AreEqual(2, coexist.InsertedOperationCount);
        Assert.AreEqual(0, coexist.Conflicts.Count);
        Assert.AreEqual("标题一", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual("跟进中", await ScalarTextAsync(database.Path, "SELECT status FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(title1.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"));
        Assert.AreEqual(status1.OpId, await EffectiveOpIdAsync(database.Path, "n1", "status"));

        // 同字段 successor。
        var title2 = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"标题二\"", logicalVersion: 3, baseOpId: title1.OpId);
        var succ = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { title2 }));
        Assert.AreEqual(1, succ.InsertedOperationCount);
        Assert.AreEqual(0, succ.Conflicts.Count, "successor 无冲突。");
        Assert.AreEqual("标题二", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(title2.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"));

        // 同字段真并发（base 不在当前链上）：高 tuple 胜。
        var concurrentWinner = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"并发高\"", logicalVersion: 9, baseOpId: titleBase);
        var winnerResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { concurrentWinner }));
        Assert.AreEqual(1, winnerResult.InsertedOperationCount);
        Assert.AreEqual(1, winnerResult.Conflicts.Count, "真并发必须产生 lww 冲突。");
        Assert.AreEqual(concurrentWinner.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"));
        Assert.AreEqual("并发高", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(concurrentWinner.OpId, await ScalarTextAsync(database.Path, "SELECT winner_op_id FROM sync_conflicts WHERE loser_op_id='" + title2.OpId + "'"), "并发 winner 覆盖 successor。");

        // 同字段真并发低 tuple：败者，FV 不变、多一条冲突。
        var concurrentLoser = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"并发低\"", logicalVersion: 8, baseOpId: titleBase);
        var loserResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { concurrentLoser }));
        Assert.AreEqual(1, loserResult.InsertedOperationCount);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "每个并发 pair 一条冲突。");
        Assert.AreEqual(concurrentWinner.OpId, await EffectiveOpIdAsync(database.Path, "n1", "title"), "败者不得改 FV。");
        Assert.AreEqual("并发高", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"), "败者不得改物理值。");
        Assert.AreEqual("conflict_loser", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
    }

    [TestMethod]
    public async Task ApplySegment_OldGenerationHighLogicalVersionUpdate_IsRetainedWithOpsAuditCursorOnly()
    {
        await using var database = await CreateDatabaseAsync();
        var (oldOps, oldMarkerOpId) = await ApplyGenerationBatchAsync(database, GenerationOther, ["n1"]);
        await ApplyGenerationBatchAsync(
            database, Generation, ["n1"], logicalVersion: 2, markerBaseOpId: oldMarkerOpId, sampleSuffix: "2");

        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var stale = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"旧代高版本\"",
            logicalVersion: 9999, baseOpId: NodeOpId(oldOps, "n1", "title"));
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { stale }));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count, "旧代不得产生 lww 冲突。");
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "审计前进。");
        Assert.AreEqual(storedBefore + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_OldGenerationEntityDelete_IsRetainedWithoutRowOrTombstoneOrFvOrConflict()
    {
        await using var database = await CreateDatabaseAsync();
        var (oldOps, oldMarkerOpId) = await ApplyGenerationBatchAsync(database, GenerationOther, ["n1"]);
        await ApplyGenerationBatchAsync(
            database, Generation, ["n1"], logicalVersion: 2, markerBaseOpId: oldMarkerOpId, sampleSuffix: "2");

        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var staleDelete = ReplicationV2SegmentBuilder.EntityDeleteOp(
            "progress_nodes", "n1", logicalVersion: 9999, baseOpId: NodeOpId(oldOps, "n1", "$entity"));
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { staleDelete }));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "行必须保留。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "不得写 tombstone。");
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='$entity' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(storedBefore + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_EmptyBaseAndMissingAncestor_AreRetainedUnderCurrentGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var storedBefore = await StoredOpCountAsync(database);

        var emptyBase = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"无基\"", logicalVersion: 5);
        var missingAncestor = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"缺祖先\"", logicalVersion: 6, baseOpId: OpId(60));
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { emptyBase, missingAncestor }));

        Assert.AreEqual(2, result.InsertedOperationCount);
        Assert.AreEqual(2, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log WHERE result='retained_stale' AND item_id='n1'"));
        Assert.AreEqual(storedBefore + 2, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_LoserGenerationSuccessorBase_IsRetainedUnderCurrentGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, GenerationHighTuple, ["n1"], deviceId: DeviceHighTuple);
        var (loserOps, _) = await ApplyGenerationBatchAsync(database, GenerationLowTuple, ["n1"], deviceId: DeviceLowTuple);

        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var successor = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"败代后继\"",
            logicalVersion: 50, baseOpId: NodeOpId(loserOps, "n1", "title"));
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { successor }));

        Assert.AreEqual(1, result.InsertedOperationCount);
        Assert.AreEqual(1, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "不得新增冲突（保留原有 1 条 generation 并发）。");
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(storedBefore + 1, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"));
    }

    [TestMethod]
    public async Task ApplySegment_SameGenerationDeleteThenFieldUpdate_BlockedDeletedWithoutResurrectionOrFvAdvance()
    {
        await using var database = await CreateDatabaseAsync();
        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var entityBase = NodeOpId(ops, "n1", "$entity");
        var titleBase = NodeOpId(ops, "n1", "title");

        var del = ReplicationV2SegmentBuilder.EntityDeleteOp("progress_nodes", "n1", logicalVersion: 2, baseOpId: entityBase);
        var deleteResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { del }));
        Assert.AreEqual(1, deleteResult.InsertedOperationCount);
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "本代 delete 删除行。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "本代 delete 写 tombstone。");
        Assert.AreEqual(del.OpId, await EffectiveOpIdAsync(database.Path, "n1", "$entity"), "entity FV 指向 delete op。");

        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var update = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "title", "\"复活尝试\"", logicalVersion: 3, baseOpId: titleBase);
        var updateResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { update }));

        Assert.AreEqual(1, updateResult.InsertedOperationCount);
        Assert.AreEqual(1, updateResult.BlockedByDeleteCount);
        Assert.AreEqual(0, updateResult.Conflicts.Count);
        Assert.AreEqual("blocked_deleted", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "不得复活。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 保持。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "字段 FV 不推进。");
        Assert.AreEqual(titleBase, await EffectiveOpIdAsync(database.Path, "n1", "title"), "title FV 仍指向删除前的原 op。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task ApplySegment_CycleAndCrossRegisterUnderCurrentGeneration_OperationIdentityConflictWithFullSnapshotRollback()
    {
        // 场景 1：cycle。两个 batch 的 title op 互为 base；barrier 的 D-1 resolver 必须 OIC 整段回滚。
        await using (var database = await CreateDatabaseAsync())
        {
            await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
            var batchA = ReplicationV2SegmentBuilder.NewBatchId();
            var batchB = ReplicationV2SegmentBuilder.NewBatchId();
            var opA = ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "n1", "title", "\"甲\"", logicalVersion: 2, baseOpId: OpId(2), batchId: batchA);
            var opB = ReplicationV2SegmentBuilder.SetOp(OpId(2), "progress_nodes", "n1", "title", "\"乙\"", logicalVersion: 1, baseOpId: OpId(1), batchId: batchB);
            var before = await SnapshotAsync(database.Path);
            var cycleSegment = await BuildSegmentNextAsync(database, new[] { opA, opB });

            var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                ApplyAsync(database, cycleSegment));

            Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "cycle 必须整段回滚，12 表逐行不变。");
        }

        // 场景 2：cross-register。title op 的 base 指向 status op。
        await using (var database = await CreateDatabaseAsync())
        {
            await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
            var batchC = ReplicationV2SegmentBuilder.NewBatchId();
            var batchD = ReplicationV2SegmentBuilder.NewBatchId();
            var opA = ReplicationV2SegmentBuilder.SetOp(OpId(3), "progress_nodes", "n1", "title", "\"甲\"", logicalVersion: 2, baseOpId: OpId(4), batchId: batchC);
            var opB = ReplicationV2SegmentBuilder.SetOp(OpId(4), "progress_nodes", "n1", "status", "\"未开始\"", batchId: batchD);
            var before = await SnapshotAsync(database.Path);
            var crossSegment = await BuildSegmentNextAsync(database, new[] { opA, opB });

            var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                ApplyAsync(database, crossSegment));

            Assert.AreEqual(ReplicationV2ApplyErrorCode.OperationIdentityConflict, exception.Code);
            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "cross-register 必须整段回滚，12 表逐行不变。");
        }
    }

    [TestMethod]
    public async Task ApplySegment_LegacyNoCurrent_CreateUpdateDelete_SucceedWithEmptyPhysicalGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var create = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1");
        var createResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, create));
        Assert.AreEqual(create.Count, createResult.InsertedOperationCount);
        Assert.AreEqual(0, createResult.RetainedStaleCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "legacy create 物理 generation 为空。");

        var update = ReplicationV2SegmentBuilder.SetOp(
            ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "status", "\"跟进中\"",
            logicalVersion: 2, baseOpId: NodeOpId(create, "n1", "status"));
        var updateResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { update }));
        Assert.AreEqual(1, updateResult.InsertedOperationCount);
        Assert.AreEqual(0, updateResult.RetainedStaleCount);
        Assert.AreEqual(0, updateResult.Conflicts.Count);
        Assert.AreEqual("跟进中", await ScalarTextAsync(database.Path, "SELECT status FROM progress_nodes WHERE id='n1'"), "legacy update 物化。");
        Assert.AreEqual(update.OpId, await EffectiveOpIdAsync(database.Path, "n1", "status"));
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "legacy update 后物理 generation 仍为空。");

        var del = ReplicationV2SegmentBuilder.EntityDeleteOp(
            "progress_nodes", "n1", logicalVersion: 3, baseOpId: NodeOpId(create, "n1", "$entity"));
        var deleteResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { del }));
        Assert.AreEqual(1, deleteResult.InsertedOperationCount);
        Assert.AreEqual(0, deleteResult.RetainedStaleCount);
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "legacy delete 删行。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "legacy delete 写 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task FaultInjection_GenerationWinner_EveryWriteSurfaceRollsBackAllTables()
    {
        var injectionPoints = new (string Name, string Trigger)[]
        {
            ("ops-insert", "CREATE TRIGGER fail_ops BEFORE INSERT ON replication_ops WHEN NEW.kind='replace_generation' BEGIN SELECT RAISE(ABORT,'injected'); END"),
            ("domain-delete", "CREATE TRIGGER fail_domain_delete BEFORE DELETE ON progress_nodes BEGIN SELECT RAISE(ABORT,'injected'); END"),
            ("domain-insert", "CREATE TRIGGER fail_domain_insert BEFORE INSERT ON progress_nodes WHEN NEW.plan_generation_id!='' BEGIN SELECT RAISE(ABORT,'injected'); END"),
            ("fv-write", "CREATE TRIGGER fail_fv BEFORE INSERT ON replication_field_versions WHEN NEW.tbl='progress_nodes' BEGIN SELECT RAISE(ABORT,'injected'); END"),
            ("audit-write", "CREATE TRIGGER fail_audit BEFORE INSERT ON edit_log WHEN NEW.source='c2c-v2' BEGIN SELECT RAISE(ABORT,'injected'); END"),
            ("cursor-write", "CREATE TRIGGER fail_cursor BEFORE INSERT ON replication_peer_cursors BEGIN SELECT RAISE(ABORT,'injected'); END"),
        };

        foreach (var (name, trigger) in injectionPoints)
        {
            await using var database = await CreateDatabaseAsync();
            if (name != "cursor-write")
            {
                await SeedLegacyNodeAsync(database, "rx-a");
            }

            await database.ExecuteAsync(trigger);
            var before = await SnapshotAsync(database.Path);
            var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2"]);
            var segment = await BuildSegmentNextAsync(database, ops);

            await Assert.ThrowsExceptionAsync<SqliteException>(() =>
                ApplyAsync(database, segment));

            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), $"{name} 注入后必须整体回滚。");
            Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"), $"{name} 后 integrity 必须 ok。");
        }
    }

    // ─────────────── 阶段 D-3b：普通 create/restore 完整性与同段 marker 顺序 ───────────────

    /// <summary>D-3b：合法同代普通 create batch：$entity + plan_generation_id 锚 + 20 字段（无 marker），
    /// 全部带可区分样本值。removeField 移除一个必填字段构造残缺批；entityBaseOpId 让 $entity 经 base 链
    /// 归属 current（用于缺锚批的构造）。</summary>
    private static IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> SameGenCreateOps(
        string generation,
        string nodeId,
        long logicalVersion = 2,
        string? removeField = null,
        string? batchId = null,
        string? entityBaseOpId = null)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>(
            ReplicationV2SegmentBuilder.ReplacementBatchOps(
                generation,
                [nodeId],
                batchId: batchId ?? ReplicationV2SegmentBuilder.NewBatchId(),
                logicalVersion: logicalVersion,
                nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field)));
        ops.RemoveAt(0);
        if (entityBaseOpId is not null)
        {
            var entityIndex = ops.FindIndex(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal));
            ops[entityIndex] = ops[entityIndex] with { BaseOpId = entityBaseOpId };
        }

        if (removeField is not null)
        {
            ops.RemoveAt(ops.FindIndex(op =>
                string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)
                && string.Equals(op.Field, removeField, StringComparison.Ordinal)));
        }

        return ops;
    }

    /// <summary>D-3b：直插 replication_field_versions 的节点字段 FV（配合 InsertOpsAsync 的既有 op）。</summary>
    private static async Task SeedNodeFieldVersionAsync(
        TemporaryV11Database database, string nodeId, string field, string opId, long logicalVersion = 50)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO replication_field_versions(tbl, item_id, field, logical_version, origin_device_id, op_id)
            VALUES('progress_nodes', $itemId, $field, $lv, $origin, $opId)
            """;
        command.Parameters.AddWithValue("$itemId", nodeId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$lv", logicalVersion);
        command.Parameters.AddWithValue("$origin", ReplicationV2SegmentBuilder.DeviceId);
        command.Parameters.AddWithValue("$opId", opId);
        await command.ExecuteNonQueryAsync();
        transaction.Commit();
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_SameGenerationCompleteCreate_MaterializesTwentyOneFieldsWithPhysicalGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var storedBefore = await StoredOpCountAsync(database);
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");

        var batch = SameGenCreateOps(Generation, "n2");
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, batch));

        Assert.AreEqual(batch.Count, result.InsertedOperationCount);
        Assert.AreEqual(batch.Count, result.AppliedRegisterCount, "$entity + 21 字段全部 applied/winner。");
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        await AssertDeclaredNodeAsync(database, "n2", Generation);
        Assert.AreEqual(Generation, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n2'"), "物理 plan_generation_id 必须写 current。");
        await AssertNodeFvsAsync(database, batch, "n2");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='n2' AND field='plan_generation_id'"), "锚 FV 必须指向 wire 锚 op。");
        Assert.AreEqual(batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log WHERE source='c2c-v2' AND item_id='n2' AND result='applied'"), "逐 op 审计 applied。");
        Assert.AreEqual(auditBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"));
        Assert.AreEqual(storedBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_SameGenerationCompleteRestore_FullRestoreClearsTombstone()
    {
        await using var database = await CreateDatabaseAsync();
        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var entityBase = NodeOpId(ops, "n1", "$entity");

        var del = ReplicationV2SegmentBuilder.EntityDeleteOp("progress_nodes", "n1", logicalVersion: 2, baseOpId: entityBase);
        var deleteResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { del }));
        Assert.AreEqual(1, deleteResult.AppliedRegisterCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "本代 delete 写 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"));

        // 合法同代 restore：$entity 是 delete 的后继、20 字段是删除前原 op 的后继 → 零冲突完整恢复。
        var restore = SameGenCreateOps(Generation, "n1", logicalVersion: 3).ToList();
        var entityIndex = restore.FindIndex(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal));
        restore[entityIndex] = restore[entityIndex] with { BaseOpId = del.OpId };
        for (var index = 0; index < restore.Count; index++)
        {
            if (!string.Equals(restore[index].Field, "$entity", StringComparison.Ordinal))
            {
                restore[index] = restore[index] with { BaseOpId = NodeOpId(ops, "n1", restore[index].Field) };
            }
        }

        var restoreResult = await ApplyAsync(database, await BuildSegmentNextAsync(database, restore));

        Assert.AreEqual(0, restoreResult.RetainedStaleCount);
        Assert.AreEqual(0, restoreResult.Conflicts.Count);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "restore 重建行。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "restore 必须清 tombstone。");
        await AssertDeclaredNodeAsync(database, "n1", Generation);
        Assert.AreEqual(Generation, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "restore 物理 generation 写 current。");
        await AssertNodeFvsAsync(database, restore, "n1");
        Assert.AreEqual(
            restore.Single(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal)).OpId,
            await EffectiveOpIdAsync(database.Path, "n1", "$entity"),
            "entity FV 指向 restore op。");
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_CreateWithoutPlanGenerationAnchor_IsDomainInvariantViolationWithZeroChange()
    {
        // $entity 经 base 链归属 current 而获胜，但批内无 plan_generation_id 锚、普通字段 unknown →
        // 完整 21 字段不成立 → 必须 DVI 整段回滚，不得部分物化。
        await using var database = await CreateDatabaseAsync();
        var (ops, _) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var entityBase = NodeOpId(ops, "n1", "$entity");
        var batchId = ReplicationV2SegmentBuilder.NewBatchId();
        var batch = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", "$entity", """{"state":"active"}""",
                logicalVersion: 2, baseOpId: entityBase, batchId: batchId),
        };
        foreach (var field in AllNodeFields)
        {
            batch.Add(ReplicationV2SegmentBuilder.SetOp(
                ReplicationV2SegmentBuilder.NewOpId(), "progress_nodes", "n1", field,
                ReplicationV2SegmentBuilder.NodeFieldSampleValue(field), logicalVersion: 2, batchId: batchId));
        }

        var before = await SnapshotAsync(database.Path);
        var segment = await BuildSegmentNextAsync(database, batch);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "缺锚 create 必须 DVI 且 12 表逐行零变化。");
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_CreateMissingOriginalField_IsDomainInvariantViolationWithZeroChange()
    {
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var batch = SameGenCreateOps(Generation, "n2", removeField: "title");
        var before = await SnapshotAsync(database.Path);
        var segment = await BuildSegmentNextAsync(database, batch);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "残缺 create 必须 DVI 且 12 表逐行零变化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "不得先建默认占位行。");
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_CreateWithLosingGenerationAnchor_IsDomainInvariantViolationWithZeroChange()
    {
        // $entity 获胜但 plan_generation_id 锚败给既有更高 tuple FV → 21 字段并非全部 winner → DVI。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var anchor = ReplicationV2SegmentBuilder.GenerationAnchorOp("n2", Generation, opId: OpId(41), logicalVersion: 50)
            with { OriginSeq = 5000 };
        await InsertOpsAsync(database, anchor);
        await SeedNodeFieldVersionAsync(database, "n2", "plan_generation_id", anchor.OpId);
        var before = await SnapshotAsync(database.Path);
        // 直插的种子 op 只作既有证据，不计入本段 relay 基址：从 cursor+1 起段、origin_seq 从当前 op 数起。
        var count = await StoredOpCountAsync(database);
        var batch = SameGenCreateOps(Generation, "n2", logicalVersion: 30);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
            batch.Select((op, index) => op with { OriginSeq = count + index }).ToArray(),
            fromRelaySeq: count);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "锚 loser 必须 DVI 且 12 表逐行零变化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "不得先建默认占位行。");
    }

    [TestMethod]
    public async Task ApplySegment_CurrentExists_CreateWithLosingRequiredField_IsDomainInvariantViolationWithZeroChange()
    {
        // $entity 获胜但必填字段 title 败给既有更高 tuple FV → 必须 DVI，不得部分物化。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var titleOp = ReplicationV2SegmentBuilder.SetOp(
            OpId(42), "progress_nodes", "n2", "title", "\"占位\"", logicalVersion: 50)
            with { OriginSeq = 5001 };
        await InsertOpsAsync(database, titleOp);
        await SeedNodeFieldVersionAsync(database, "n2", "title", titleOp.OpId);
        var before = await SnapshotAsync(database.Path);
        var count = await StoredOpCountAsync(database);
        var batch = SameGenCreateOps(Generation, "n2", logicalVersion: 30);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
            batch.Select((op, index) => op with { OriginSeq = count + index }).ToArray(),
            fromRelaySeq: count);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "必填字段 loser 必须 DVI 且 12 表逐行零变化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "不得先建默认占位行。");
    }

    [TestMethod]
    public async Task ApplySegment_OldGenerationCompleteCreate_HighLogicalVersion_AllRetainedWithZeroDomainChange()
    {
        // 完整 21 字段批但锚属旧代 → 全部 retained（不是 DVI）：零 row/tombstone/FV/conflict，ops/audit/cursor 前进。
        await using var database = await CreateDatabaseAsync();
        await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");
        var storedBefore = await StoredOpCountAsync(database);

        var batch = SameGenCreateOps(GenerationOther, "n2", logicalVersion: 9999);
        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, batch));

        Assert.AreEqual(batch.Count, result.InsertedOperationCount);
        Assert.AreEqual(batch.Count, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "domain 逐值不变。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "tombstone 不变。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "node FV 逐值不变。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "旧代 create 不得物化。");
        Assert.AreEqual(batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log WHERE result='retained_stale'"), "全部审计 retained_stale。");
        Assert.AreEqual(auditBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "审计总数前进。");
        Assert.AreEqual(storedBefore + batch.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_LegacyNoCurrent_RestoreCompleteBatch_SucceedsWithEmptyPhysicalGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var create = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1");
        await ApplyAsync(database, await BuildSegmentNextAsync(database, create));
        var entityBase = NodeOpId(create, "n1", "$entity");

        var del = ReplicationV2SegmentBuilder.EntityDeleteOp("progress_nodes", "n1", logicalVersion: 2, baseOpId: entityBase);
        await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { del }));
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"));

        // 合法 legacy restore：$entity 是 delete 的后继、20 字段是删除前原 op 的后继 → 零冲突完整恢复。
        var restore = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1", logicalVersion: 3).ToList();
        var entityIndex = restore.FindIndex(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal));
        restore[entityIndex] = restore[entityIndex] with { BaseOpId = del.OpId };
        for (var index = 0; index < restore.Count; index++)
        {
            if (!string.Equals(restore[index].Field, "$entity", StringComparison.Ordinal))
            {
                restore[index] = restore[index] with { BaseOpId = NodeOpId(create, "n1", restore[index].Field) };
            }
        }

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, restore));

        Assert.AreEqual(restore.Count, result.InsertedOperationCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "legacy restore 重建行。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "legacy restore 清 tombstone。");
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n1'"), "legacy restore 物理 generation 必须为空。");
        await AssertNodeFvsAsync(database, restore, "n1");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
    }

    [TestMethod]
    public async Task ApplySegment_LegacyRestoreWithUniformLogicalVersionNotWinningDelete_IsDomainInvariantViolationAndRollsBack()
    {
        await using var database = await CreateDatabaseAsync();
        var create = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1");
        await ApplyAsync(database, await BuildSegmentNextAsync(database, create));
        var entityBase = NodeOpId(create, "n1", "$entity");
        var delete = ReplicationV2SegmentBuilder.EntityDeleteOp(
            "progress_nodes",
            "n1",
            logicalVersion: 2,
            baseOpId: entityBase);
        await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { delete }));
        var before = await SnapshotAsync(database.Path);

        var restore = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1", logicalVersion: 2)
            .Select(operation => operation with { OriginDeviceId = "pc-zzzzzzzz" })
            .ToList();
        for (var index = 0; index < restore.Count; index++)
        {
            restore[index] = restore[index] with
            {
                BaseOpId = string.Equals(restore[index].Field, "$entity", StringComparison.Ordinal)
                    ? delete.OpId
                    : NodeOpId(create, "n1", restore[index].Field),
            };
        }
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(async () =>
            await ApplyAsync(database, await BuildSegmentNextAsync(database, restore)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"));
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"));
    }

    [TestMethod]
    public async Task ApplySegment_Ordering_LegacyOrdinaryBeforeFirstMarker_MarkerSnapshotWins()
    {
        // 同段：无 current 的 legacy 普通 create 先按 legacy 处理（applied），随后首代 winner marker
        // 完整 snapshot 决定最终节点集合/值（legacy 行被 replace 清除 + marker 身份 tombstone）。
        await using var database = await CreateDatabaseAsync();
        var legacy = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n1");
        var markerOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation, ["n2"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var combined = legacy.Concat(markerOps).ToArray();

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, combined));

        Assert.AreEqual(combined.Length, result.InsertedOperationCount);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "marker snapshot 决定最终集合。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n1'"), "legacy 行被 marker replace 清除。");
        await AssertDeclaredNodeAsync(database, "n2", Generation);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "被替换 legacy 行写 tombstone。");
        Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, "n1", "deleted_at"), "tombstone 用 marker created_at。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"), "marker 前的 legacy ordinary 仍按 legacy applied。");
        Assert.AreEqual(combined.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 到段尾。");
    }

    [TestMethod]
    public async Task ApplySegment_Ordering_MarkerWinnerThenSameGenerationOrdinary_Applies()
    {
        // 同段：earlier winner marker 后，later 同代 ordinary create 可应用（含物理 generation）。
        await using var database = await CreateDatabaseAsync();
        var markerOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation, ["n1"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var ordinary = SameGenCreateOps(Generation, "n2");
        var combined = markerOps.Concat(ordinary).ToArray();

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, combined));

        Assert.AreEqual(combined.Length, result.InsertedOperationCount);
        Assert.AreEqual(0, result.RetainedStaleCount);
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"));
        await AssertDeclaredNodeAsync(database, "n1", Generation);
        await AssertDeclaredNodeAsync(database, "n2", Generation);
        Assert.AreEqual(Generation, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n2'"), "marker 后同代 ordinary 写物理 generation。");
        await AssertNodeFvsAsync(database, ordinary, "n2");
        Assert.AreEqual(combined.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 到段尾。");
    }

    [TestMethod]
    public async Task ApplySegment_Ordering_CurrentAOrdinaryAnchorBBeforeWinnerMarkerB_RetainedThenMarkerSnapshot()
    {
        // current=A 时，普通锚 B 若位于 winner marker B 之前仍按当时 A 判定 retained；
        // marker B 获胜后其快照决定最终节点集合，retained 批不得有任何物化/tombstone/FV。
        await using var database = await CreateDatabaseAsync();
        var (firstOps, firstMarkerOpId) = await ApplyGenerationBatchAsync(database, Generation, ["n1"]);
        var storedBefore = await StoredOpCountAsync(database);
        var ordinaryB = SameGenCreateOps(GenerationOther, "n2", logicalVersion: 2);
        var markerB = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            GenerationOther, ["n3"], logicalVersion: 3, markerBaseOpId: firstMarkerOpId,
            nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var combined = ordinaryB.Concat(markerB).ToArray();

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, combined));

        Assert.AreEqual(combined.Length, result.InsertedOperationCount);
        Assert.AreEqual(ordinaryB.Count, result.RetainedStaleCount, "marker B 之前的锚 B ordinary 按当时 current=A 判定 retained。");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "只有 marker B 快照物化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('n1','n2')"), "n1 被 B replace 清除，n2 从未物化。");
        await AssertDeclaredNodeAsync(database, "n3", GenerationOther);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n1'"), "n1 由 marker B 写 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='n2'"), "retained 不得写 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id='n2'"), "retained 无 FV。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"));
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n2' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(storedBefore + combined.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 到段尾。");
    }

    [TestMethod]
    public async Task ApplySegment_Ordering_MarkerWinnerThenOldUnknownRetainedAndSameGenerationApplied()
    {
        // marker B 获胜后：旧代 A create 与 unknown create 必须 retained（不得复活/污染），
        // 同代 B create 可 applied。最终 domain/FV/audit/conflict/cursor 逐项断言。
        await using var database = await CreateDatabaseAsync();
        var markerB = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation, ["n1"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var ordinaryA = SameGenCreateOps(GenerationOther, "n2", logicalVersion: 2);
        var unknown = NodeCreateOps(ReplicationV2SegmentBuilder.NewBatchId(), "n3");
        var ordinaryB = SameGenCreateOps(Generation, "n4", logicalVersion: 2);
        var combined = markerB.Concat(ordinaryA).Concat(unknown).Concat(ordinaryB).ToArray();

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, combined));

        Assert.AreEqual(combined.Length, result.InsertedOperationCount);
        Assert.AreEqual(ordinaryA.Count + unknown.Count, result.RetainedStaleCount, "旧代与 unknown create 必须 retained。");
        Assert.AreEqual(0, result.Conflicts.Count);
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "只有 marker n1 与同代 ordinary n4 物化。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id IN ('n2','n3')"), "旧代/unknown 不得物化。");
        await AssertDeclaredNodeAsync(database, "n1", Generation);
        await AssertDeclaredNodeAsync(database, "n4", Generation);
        Assert.AreEqual(Generation, await ScalarTextAsync(database.Path, "SELECT plan_generation_id FROM progress_nodes WHERE id='n4'"), "同代 ordinary 写物理 generation。");
        await AssertNodeFvsAsync(database, ordinaryB, "n4");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id IN ('n2','n3')"), "retained 不得污染 tombstone。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_field_versions WHERE item_id IN ('n2','n3')"), "retained 无 node FV。");
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n2' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n3' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual("applied", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n4' AND field='title' ORDER BY id DESC LIMIT 1"));
        Assert.AreEqual(combined.Length, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 到段尾。");
    }

    [TestMethod]
    public async Task ApplySegment_MarkerWinnerThenIncompleteOrdinaryCreate_WholeSegmentRollsBack()
    {
        // marker winner 已写入的内容 + 随后残缺 ordinary create 的 DVI 必须同事务整体回滚。
        await using var database = await CreateDatabaseAsync();
        var markerOps = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            Generation, ["n1"], nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field));
        var incomplete = SameGenCreateOps(Generation, "n2", removeField: "title");
        var combined = markerOps.Concat(incomplete).ToArray();
        var before = await SnapshotAsync(database.Path);
        var segment = await BuildSegmentNextAsync(database, combined);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            ApplyAsync(database, segment));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.DomainInvariantViolation, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "marker 已写内容与残缺 create 必须整体回滚。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "marker 的写入也被回滚。");
        Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));
    }

    // ───────────────────── 阶段 D-4b：并发 generation 收敛 / 第三代恢复 / 六面故障 ─────────────────────

    /// <summary>固定 property seed（报告用，写进测试名与消息）：生成多轮 A/B 到达顺序排列。</summary>
    private const int ConvergencePropertySeed = 20260811;

    private const int ConvergenceScenarioCount = 10;

    /// <summary>D-4b：确定性 32 位小写 hex batch_id（正反序独立库逐行对拍的前提）。</summary>
    private const string BatchIdA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string BatchIdB = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string BatchIdC = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";

    /// <summary>
    /// D-4b：构造真并发的完整 generation replacement batch（A/B 均无 base，共同无祖先，
    /// 绝非 successor 伪造），全部 op 使用确定性 op_id/batch_id，使正反序两个独立库可逐行对拍。
    /// markerBaseOpId 只用于第三代的 successor 构造。
    /// </summary>
    private static IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ConcurrentReplacementOps(
        string generation,
        IReadOnlyList<string> nodeIds,
        string deviceId,
        long logicalVersion,
        string batchId,
        string sampleSuffix,
        long firstOpId,
        string markerBaseOpId = "")
    {
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(
            generation,
            nodeIds,
            batchId: batchId,
            logicalVersion: logicalVersion,
            deviceId: deviceId,
            createdAt: MarkerCreatedAt,
            markerBaseOpId: markerBaseOpId,
            nodeFieldValue: field => ReplicationV2SegmentBuilder.NodeFieldSampleValue(field, sampleSuffix));
        return ops.Select((op, index) => op with { OpId = OpId((int)(firstOpId + index)) }).ToArray();
    }

    private static string MarkerGeneration(ReplicationV2SegmentBuilder.BuildOp marker) =>
        JsonDocument.Parse(marker.ValueJson).RootElement.GetProperty("plan_generation_id").GetString()!;

    private static ReplicationV2SegmentBuilder.BuildOp MarkerOf(IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops) =>
        ops.Single(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal));

    /// <summary>冻结总序 (logical_version, origin_device_id, op_id) 比较；generation 字符串绝不参与。</summary>
    private static int CompareFrozenTuple(
        long lvA, string deviceA, string opIdA,
        long lvB, string deviceB, string opIdB)
    {
        var version = lvA.CompareTo(lvB);
        if (version != 0)
        {
            return version;
        }

        var device = string.CompareOrdinal(deviceA, deviceB);
        return device != 0 ? device : string.CompareOrdinal(opIdA, opIdB);
    }

    /// <summary>
    /// D-4b oracle：按冻结 tuple 直接计算 winner/loser，再对库内实际 SQL 状态逐项断言。
    /// 断言 current marker、node set、21 字段、marker/node FV、tombstone、冲突身份全部与 oracle 一致。
    /// </summary>
    private static async Task AssertConvergenceOracleAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> aOps,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> bOps,
        string aSuffix,
        string bSuffix,
        string label,
        int extraFirstSeenOps = 0)
    {
        var aMarker = MarkerOf(aOps);
        var bMarker = MarkerOf(bOps);
        var compare = CompareFrozenTuple(
            aMarker.LogicalVersion, aMarker.OriginDeviceId, aMarker.OpId,
            bMarker.LogicalVersion, bMarker.OriginDeviceId, bMarker.OpId);
        Assert.AreNotEqual(0, compare, $"{label}: 并发 A/B 的冻结 tuple 必须可区分。");
        var winnerOps = compare > 0 ? aOps : bOps;
        var loserOps = compare > 0 ? bOps : aOps;
        var winnerMarker = compare > 0 ? aMarker : bMarker;
        var loserMarker = compare > 0 ? bMarker : aMarker;
        var winnerGen = MarkerGeneration(winnerMarker);
        var loserGen = MarkerGeneration(loserMarker);
        var winnerSuffix = compare > 0 ? aSuffix : bSuffix;

        Assert.AreEqual(winnerMarker.OpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), $"{label}: marker FV 必须指向冻结 tuple winner。");
        Assert.AreEqual(winnerGen, await ReadCurrentGenerationAsync(database), $"{label}: current generation 必须属 winner。");
        Assert.IsTrue(string.CompareOrdinal(winnerGen, loserGen) < 0, $"{label}: winner 的 generation 字符串必须低于 loser——证明 winner 绝非按 generation 字符串选择。");

        var winnerNodes = winnerOps
            .Where(op => !string.Equals(op.ItemId, "$plan", StringComparison.Ordinal))
            .Select(op => op.ItemId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        var loserOnly = loserOps
            .Where(op => !string.Equals(op.ItemId, "$plan", StringComparison.Ordinal))
            .Select(op => op.ItemId)
            .Distinct(StringComparer.Ordinal)
            .Where(id => !winnerNodes.Contains(id, StringComparer.Ordinal))
            .ToArray();

        Assert.AreEqual((long)winnerNodes.Length, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), $"{label}: node set 必须属 winner。");
        foreach (var nodeId in winnerNodes)
        {
            await AssertDeclaredNodeAsync(database, nodeId, winnerGen, winnerSuffix);
            await AssertNodeFvsAsync(database, winnerOps, nodeId);
        }

        await using (var paramConnection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False"))
        {
            await paramConnection.OpenAsync();
            await using var parameter = paramConnection.CreateCommand();
            parameter.CommandText = "SELECT COUNT(*) FROM progress_nodes WHERE plan_generation_id<>$g";
            parameter.Parameters.AddWithValue("$g", winnerGen);
            Assert.AreEqual(0L, Convert.ToInt64(await parameter.ExecuteScalarAsync(), CultureInfo.InvariantCulture), $"{label}: 全部行物理 generation 属 winner。");
        }

        foreach (var nodeId in loserOnly)
        {
            Assert.AreEqual(0L, await ScalarLongAsync(database.Path, $"SELECT COUNT(*) FROM progress_nodes WHERE id='{nodeId}'"), $"{label}: loser 独有节点 {nodeId} 不得存在。");
        }

        // tombstone 断言不做在共享 oracle 中：其存在性依赖 loser 是否曾先物化（正序有、反序无），
        // 由具体测试按到达序断言 winner marker 身份。
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), $"{label}: 真并发恰一条 $generation 冲突。");
        Assert.AreEqual("progress_nodes", await ScalarTextAsync(database.Path, "SELECT tbl FROM sync_conflicts"), label);
        Assert.AreEqual("$plan", await ScalarTextAsync(database.Path, "SELECT item_id FROM sync_conflicts"), label);
        Assert.AreEqual("$generation", await ScalarTextAsync(database.Path, "SELECT field FROM sync_conflicts"), label);
        Assert.AreEqual(winnerMarker.OpId, await ScalarTextAsync(database.Path, "SELECT winner_op_id FROM sync_conflicts"), $"{label}: 冲突 winner 身份必须稳定。");
        Assert.AreEqual(loserMarker.OpId, await ScalarTextAsync(database.Path, "SELECT loser_op_id FROM sync_conflicts"), $"{label}: 冲突 loser 身份必须稳定。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field<>'$generation'"), $"{label}: 不得产生节点字段冲突风暴。");

        Assert.AreEqual((long)(aOps.Count + bOps.Count + extraFirstSeenOps), await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM replication_ops"), $"{label}: 全部 A/B ops（含 restart 续发）原身份落盘。");
    }

    private static async Task<List<string>> ConvergenceStateRowsAsync(string path)
    {
        var rows = new List<string>();
        foreach (var table in new[] { "progress_nodes", "replication_field_versions", "tombstones", "sync_conflicts" })
        {
            var tableRows = await TableRowsAsync(path, table);
            tableRows.Sort(StringComparer.Ordinal);
            rows.AddRange(tableRows);
        }

        // replication_ops 排除接收侧 relay_seq（正反到达序必然不同，属 arrival 证据而非收敛状态），
        // 只比较不可变身份/载荷 12 列。
        var opRows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops
            """;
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

            opRows.Add("replication_ops:" + string.Join("|", values));
        }

        opRows.Sort(StringComparer.Ordinal);
        rows.AddRange(opRows);
        return rows;
    }

    private static async Task AssertReplaySkippedAsync(TemporaryV11Database database, byte[] segment)
    {
        var replay = await ApplyAsync(database, segment);
        Assert.IsTrue(replay.Skipped, "重复/重放到达必须 Skipped。");
        Assert.AreEqual(0, replay.InsertedOperationCount, "重复/重放不得重复物化。");
    }

    /// <summary>D-4b：同 batch 身份的 restart 续发 op（发送端 restart 后补发同事务剩余 op）。</summary>
    private static ReplicationV2SegmentBuilder.BuildOp RestartFollowUp(
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> batchOps,
        string nodeId,
        string field)
    {
        var original = batchOps.Single(op =>
            string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)
            && string.Equals(op.Field, field, StringComparison.Ordinal));
        return new(
            ReplicationV2SegmentBuilder.NewOpId(),
            original.OriginDeviceId,
            0,
            original.BatchId,
            "progress_nodes",
            nodeId,
            field,
            "set",
            original.ValueJson,
            original.LogicalVersion,
            original.OpId,
            original.CreatedAt);
    }

    /// <summary>运行一轮收敛场景；返回该轮额外的首见 op 数（restart 续发为 1，其余为 0）。</summary>
    private static async Task<int> RunConvergenceScenarioAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> aOps,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> bOps,
        int scenario)
    {
        var aFirst = ReplicationV2SegmentBuilder.BuildSegment(aOps);
        var bFirst = ReplicationV2SegmentBuilder.BuildSegment(bOps);
        var bSecond = ReplicationV2SegmentBuilder.BuildSegment(bOps, fromRelaySeq: aOps.Count + 1);
        var aSecond = ReplicationV2SegmentBuilder.BuildSegment(aOps, fromRelaySeq: bOps.Count + 1);
        var relayed = ReplicationV2SegmentBuilder.BuildSegment(
            bOps, deviceId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
        switch (scenario)
        {
            case 0: // forward：A 先、B 后
                await ApplyAsync(database, aFirst);
                await ApplyAsync(database, bSecond);
                return 0;
            case 1: // reverse：B 先、A 后
                await ApplyAsync(database, bFirst);
                await ApplyAsync(database, aSecond);
                return 0;
            case 2: // forward + duplicate-head
                await ApplyAsync(database, aFirst);
                await AssertReplaySkippedAsync(database, aFirst);
                await ApplyAsync(database, bSecond);
                return 0;
            case 3: // reverse + duplicate-head
                await ApplyAsync(database, bFirst);
                await AssertReplaySkippedAsync(database, bFirst);
                await ApplyAsync(database, aSecond);
                return 0;
            case 4: // forward + duplicate-tail（重放尾部整段）
                await ApplyAsync(database, aFirst);
                await ApplyAsync(database, bSecond);
                await AssertReplaySkippedAsync(database, bSecond);
                return 0;
            case 5: // reverse + duplicate-tail
                await ApplyAsync(database, bFirst);
                await ApplyAsync(database, aSecond);
                await AssertReplaySkippedAsync(database, aSecond);
                return 0;
            case 6: // forward + restart 续发（当前代内 successor，随后被并发 winner 整体替换）
                await ApplyAsync(database, aFirst);
                await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { RestartFollowUp(aOps, "n1", "title") }));
                var bAfterRestart = ReplicationV2SegmentBuilder.BuildSegment(bOps, fromRelaySeq: aOps.Count + 2);
                await ApplyAsync(database, bAfterRestart);
                return 1;
            case 7: // reverse + restart 续发败代 op（current=B 时锚 A 续发必须 retained）
                await ApplyAsync(database, bFirst);
                var restartRetained = await ApplyAsync(
                    database, await BuildSegmentNextAsync(database, new[] { RestartFollowUp(aOps, "n1", "title") }));
                Assert.AreEqual(1, restartRetained.RetainedStaleCount, "败代 restart 续发 op 必须 retained。");
                var aAfterRestart = ReplicationV2SegmentBuilder.BuildSegment(aOps, fromRelaySeq: bOps.Count + 2);
                await ApplyAsync(database, aAfterRestart);
                return 1;
            case 8: // forward + 第二 peer relay
                await ApplyAsync(database, aFirst);
                var peerB = await ApplyAsync(database, relayed, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
                Assert.AreEqual(bOps.Count, peerB.InsertedOperationCount, "第二 peer 首次送达原身份 ops 正常插入。");
                Assert.AreEqual(1, peerB.Conflicts.Count, "B 经第二 peer 送达仍走真实并发 marker 路径，恰一条 $generation 冲突。");
                return 0;
            case 9: // reverse + 第二 peer relay
                await ApplyAsync(database, relayed, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
                var relayedA = ReplicationV2SegmentBuilder.BuildSegment(
                    aOps, deviceId: "pc-ijklmnop", generation: "d0000000000000000000000000000004", fromRelaySeq: bOps.Count + 1);
                var peerA = await ApplyAsync(database, relayedA, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
                Assert.AreEqual(aOps.Count, peerA.InsertedOperationCount, "第二 peer 继续送达原身份 ops 正常插入。");
                return 0;
            default:
                throw new InvalidOperationException($"unknown scenario {scenario}");
        }
    }

    private static string ConvergenceScenarioName(int scenario) => scenario switch
    {
        0 => "forward",
        1 => "reverse",
        2 => "forward+dup-head",
        3 => "reverse+dup-head",
        4 => "forward+dup-tail",
        5 => "reverse+dup-tail",
        6 => "forward+restart",
        7 => "reverse+restart-loser",
        8 => "forward+second-peer",
        9 => "reverse+second-peer",
        _ => "unknown",
    };

    [TestMethod]
    public async Task ApplySegment_ConcurrentGenerations_ForwardAndReverseOrders_ConvergeToIdenticalFinalState()
    {
        // A 与 B 是共同无 base 的真并发完整 generation（lv 同为 1）；冻结 tuple (lv, device, op_id)
        // 由 device 决定 winner = B（pc-zzzzzzzz）。A 的 generation 字符串 f... 高于 B 的 a...，
        // 证明 winner 绝不按 generation 字符串比较。同一 node set 的正序/反序两个独立库必须
        // 收敛到 5 表（domain/FV/tombstone/冲突/ops）逐行一致的最终状态。
        var aSuffix = "";
        var bSuffix = "2";
        var aOps = ConcurrentReplacementOps(
            GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, aSuffix, 1001);
        var bOps = ConcurrentReplacementOps(
            GenerationHighTuple, ["n1", "n2"], DeviceHighTuple, 1, BatchIdB, bSuffix, 2001);
        Assert.IsTrue(string.CompareOrdinal(DeviceLowTuple, DeviceHighTuple) < 0, "A 的 device 必须低于 B，tuple 才能由 device 决定。");
        Assert.IsTrue(string.CompareOrdinal(GenerationLowTuple, GenerationHighTuple) > 0, "A 的 generation 字符串必须高于 B——证明不按字符串比较。");

        List<string>? forwardRows = null;
        await using (var forward = await CreateDatabaseAsync())
        {
            await ApplyAsync(forward, ReplicationV2SegmentBuilder.BuildSegment(aOps));
            await ApplyAsync(forward, ReplicationV2SegmentBuilder.BuildSegment(bOps, fromRelaySeq: aOps.Count + 1));
            await AssertConvergenceOracleAsync(forward, aOps, bOps, aSuffix, bSuffix, "正序");
            forwardRows = await ConvergenceStateRowsAsync(forward.Path);
        }

        await using (var reverse = await CreateDatabaseAsync())
        {
            await ApplyAsync(reverse, ReplicationV2SegmentBuilder.BuildSegment(bOps));
            await ApplyAsync(reverse, ReplicationV2SegmentBuilder.BuildSegment(aOps, fromRelaySeq: bOps.Count + 1));
            await AssertConvergenceOracleAsync(reverse, aOps, bOps, aSuffix, bSuffix, "反序");
            var reverseRows = await ConvergenceStateRowsAsync(reverse.Path);
            CollectionAssert.AreEqual(forwardRows, reverseRows, "正反到达序必须收敛到逐行一致：domain/FV/tombstone/冲突身份/ops。");
        }
    }

    [TestMethod]
    public async Task ApplySegment_ConcurrentGenerations_DifferentNodeSets_RemovalAndTombstoneIdentityFollowWinner()
    {
        // 不同 node set 的 A/B：最终 node set/21 字段/FV/冲突身份由冻结 tuple winner 决定；
        // 正序库中 loser 独有节点 n2 由 winner 清除并写 winner marker 身份 tombstone；反序库中
        // n2 从未物化，无需 tombstone。两库的稳定身份（current/node/FV/冲突 winner/loser）一致。
        var aSuffix = "";
        var bSuffix = "2";
        var aOps = ConcurrentReplacementOps(
            GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, aSuffix, 1001);
        var bOps = ConcurrentReplacementOps(
            GenerationHighTuple, ["n1", "n3"], DeviceHighTuple, 1, BatchIdB, bSuffix, 2001);

        await using (var forward = await CreateDatabaseAsync())
        {
            await ApplyAsync(forward, ReplicationV2SegmentBuilder.BuildSegment(aOps));
            await ApplyAsync(forward, ReplicationV2SegmentBuilder.BuildSegment(bOps, fromRelaySeq: aOps.Count + 1));
            await AssertConvergenceOracleAsync(forward, aOps, bOps, aSuffix, bSuffix, "不同 node set 正序");
            Assert.AreEqual(0L, await ScalarLongAsync(forward.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "正序：A 独有节点 n2 被 winner 清除。");
            Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(forward.Path, "n2", "deleted_at"), "正序：n2 tombstone deleted_at 用 winner marker created_at。");
            Assert.AreEqual(DeviceHighTuple, await TombstoneTextAsync(forward.Path, "n2", "by_device"), "正序：n2 tombstone by_device 用 winner origin。");
        }

        await using (var reverse = await CreateDatabaseAsync())
        {
            await ApplyAsync(reverse, ReplicationV2SegmentBuilder.BuildSegment(bOps));
            await ApplyAsync(reverse, ReplicationV2SegmentBuilder.BuildSegment(aOps, fromRelaySeq: bOps.Count + 1));
            await AssertConvergenceOracleAsync(reverse, aOps, bOps, aSuffix, bSuffix, "不同 node set 反序");
            Assert.AreEqual(0L, await ScalarLongAsync(reverse.Path, "SELECT COUNT(*) FROM tombstones"), "反序：n2 从未物化，无需 tombstone。");
            Assert.AreEqual(0L, await ScalarLongAsync(reverse.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n2'"), "反序：loser 节点不得物化。");
        }
    }

    [TestMethod]
    public async Task ApplySegment_ConcurrentConvergence_PropertySeed20260811_TenRoundsAllMatchFrozenTupleOracle()
    {
        // 固定 property seed 20260811（写进测试名/消息）：10 轮 A/B 到达顺序 + 重复/restart/第二 peer
        // relay 的确定性排列；每轮最终 domain/FV/current/winner 与冻结 tuple oracle 一致，
        // 恰一条 $generation 冲突、零节点字段冲突风暴、不引入第三个并发 marker。
        var random = new Random(ConvergencePropertySeed);
        var aSuffix = "";
        var bSuffix = "2";
        var aOps = ConcurrentReplacementOps(
            GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, aSuffix, 3001);
        var bOps = ConcurrentReplacementOps(
            GenerationHighTuple, ["n1", "n2"], DeviceHighTuple, 1, BatchIdB, bSuffix, 4001);
        const int rounds = 10;
        for (var round = 0; round < rounds; round++)
        {
            var scenario = random.Next(ConvergenceScenarioCount);
            var label = $"seed={ConvergencePropertySeed} round={round} scenario={ConvergenceScenarioName(scenario)}";
            TestContext.WriteLine(label);
            await using var database = await CreateDatabaseAsync();
            var extraOps = await RunConvergenceScenarioAsync(database, aOps, bOps, scenario);
            await AssertConvergenceOracleAsync(database, aOps, bOps, aSuffix, bSuffix, label, extraOps);
        }
    }

    [TestMethod]
    public async Task ApplySegment_ThirdGenerationRecovery_NewGenerationId_RestoresOldAContentWithoutConflictResolution()
    {
        // winner B 建立后，使用第三个全新 generation C（marker 是 current winner B 的 successor）
        // 恢复与旧 A 相同的业务内容。必须新 generation ID、完整替换成功；严禁回用 A、严禁靠
        // conflict resolution 恢复。A/B 并发冲突证据保持 open，C 不新增任何冲突。
        await using var database = await CreateDatabaseAsync();
        var aOps = ConcurrentReplacementOps(
            GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, "", 5001);
        var bOps = ConcurrentReplacementOps(
            GenerationHighTuple, ["n1", "n3"], DeviceHighTuple, 1, BatchIdB, "2", 6001);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(aOps));
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(bOps, fromRelaySeq: aOps.Count + 1));
        var bMarker = MarkerOf(bOps);
        var storedBefore = await StoredOpCountAsync(database);

        const string recoveryGeneration = "c0000000000000000000000000000003";
        Assert.AreNotEqual(GenerationLowTuple, recoveryGeneration, "恢复必须使用新 generation ID，严禁回用 A。");
        Assert.AreNotEqual(GenerationHighTuple, recoveryGeneration, "恢复必须使用新 generation ID，严禁回用 B。");
        var cOps = ConcurrentReplacementOps(
            recoveryGeneration, ["n1", "n2"], DeviceHighTuple, 2, BatchIdC, "", 7001,
            markerBaseOpId: bMarker.OpId);
        var cMarker = MarkerOf(cOps);

        var result = await ApplyAsync(database, await BuildSegmentNextAsync(database, cOps));

        Assert.AreEqual(cOps.Count, result.InsertedOperationCount, "C 全部 ops 首见原身份落盘。");
        Assert.AreEqual(0, result.Conflicts.Count, "C 是 winner successor，不得产生并发冲突。");
        Assert.AreEqual(recoveryGeneration, await ReadCurrentGenerationAsync(database), "current 必须切换为 C。");
        Assert.AreEqual(cMarker.OpId, await EffectiveOpIdAsync(database.Path, "$plan", "$generation"), "marker FV 指向 C marker。");
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "C 完整替换 node set（恢复旧 A 的 n1/n2）。");
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='n3'"), "B 独有节点必须清除。");
        Assert.AreEqual(MarkerCreatedAt, await TombstoneTextAsync(database.Path, "n3", "deleted_at"), "n3 tombstone 用 C marker created_at。");
        Assert.AreEqual(DeviceHighTuple, await TombstoneTextAsync(database.Path, "n3", "by_device"), "n3 tombstone 用 C origin。");
        await AssertDeclaredNodeAsync(database, "n1", recoveryGeneration);
        await AssertDeclaredNodeAsync(database, "n2", recoveryGeneration);
        Assert.AreEqual("title-值", await ScalarTextAsync(database.Path, "SELECT title FROM progress_nodes WHERE id='n1'"), "业务内容恢复为旧 A 样本（suffix 空）。");
        await AssertNodeFvsAsync(database, cOps, "n1");
        await AssertNodeFvsAsync(database, cOps, "n2");
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field='$generation'"), "A/B 并发冲突证据保留（不靠 resolution 恢复）。");
        Assert.AreEqual("open", await ScalarTextAsync(database.Path, "SELECT status FROM sync_conflicts"), "冲突保持 open，未被 resolution 关闭。");
        Assert.AreEqual("", await ScalarTextAsync(database.Path, "SELECT resolution FROM sync_conflicts"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field<>'$generation'"), "C 不得制造节点字段冲突风暴。");
        Assert.AreEqual(storedBefore + cOps.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), "cursor 前进。");
    }

    [TestMethod]
    public async Task ApplySegment_LosingConcurrentBatch_RetainedAcrossDuplicateRestartAndSecondPeerRelay()
    {
        // loser 先全部 retained（零 node FV/domain/tombstone/冲突改写）；随后 duplicate 重放、
        // restart 续发败代 op、第二 peer relay 重复送达全部零重复物化。
        await using var database = await CreateDatabaseAsync();
        var aOps = ConcurrentReplacementOps(
            GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, "", 8001);
        var bOps = ConcurrentReplacementOps(
            GenerationHighTuple, ["n1", "n3"], DeviceHighTuple, 1, BatchIdB, "2", 9001);
        await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(bOps));
        var aSecond = ReplicationV2SegmentBuilder.BuildSegment(aOps, fromRelaySeq: bOps.Count + 1);
        var loser = await ApplyAsync(database, aSecond);
        Assert.AreEqual(aOps.Count, loser.InsertedOperationCount);
        Assert.AreEqual(aOps.Count, loser.RetainedStaleCount);
        Assert.AreEqual(1, loser.Conflicts.Count, "真并发 loser marker 恰产生一条 $generation 冲突候选。");

        var domainBefore = await TableRowsAsync(database.Path, "progress_nodes");
        var tombBefore = await TableRowsAsync(database.Path, "tombstones");
        var fvBefore = await TableRowsAsync(database.Path, "replication_field_versions");
        var conflictBefore = await TableRowsAsync(database.Path, "sync_conflicts");
        var opsBefore = await StoredOpCountAsync(database);
        var auditBefore = await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log");

        await AssertReplaySkippedAsync(database, aSecond);

        var restartOp = RestartFollowUp(aOps, "n1", "title");
        var restart = await ApplyAsync(database, await BuildSegmentNextAsync(database, new[] { restartOp }));
        Assert.AreEqual(1, restart.InsertedOperationCount);
        Assert.AreEqual(1, restart.RetainedStaleCount);
        Assert.AreEqual("retained_stale", await ScalarTextAsync(database.Path, "SELECT result FROM edit_log WHERE source='c2c-v2' AND item_id='n1' AND field='title' ORDER BY id DESC LIMIT 1"), "败代 restart 续发 op 审计 retained_stale。");

        var relayed = ReplicationV2SegmentBuilder.BuildSegment(
            aOps, deviceId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
        var peer = await ApplyAsync(database, relayed, peerId: "pc-ijklmnop", generation: "d0000000000000000000000000000004");
        Assert.AreEqual(aOps.Count, peer.DuplicateOperationCount, "第二 peer relay 全部 duplicate。");
        Assert.AreEqual(0, peer.InsertedOperationCount);

        CollectionAssert.AreEqual(domainBefore, await TableRowsAsync(database.Path, "progress_nodes"), "losing batch 零 domain 改写。");
        CollectionAssert.AreEqual(tombBefore, await TableRowsAsync(database.Path, "tombstones"), "零 tombstone 改写。");
        CollectionAssert.AreEqual(fvBefore, await TableRowsAsync(database.Path, "replication_field_versions"), "零 node FV 改写。");
        CollectionAssert.AreEqual(conflictBefore, await TableRowsAsync(database.Path, "sync_conflicts"), "冲突证据不变。");
        Assert.AreEqual(opsBefore + 1, await StoredOpCountAsync(database), "只有 restart 续发 op 落盘。");
        Assert.AreEqual(auditBefore + 1, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM edit_log"), "只有 restart 续发 op 新增审计。");
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    public async Task FaultInjection_GenerationCursorLastWrite_OuterIteration_I_FullRollbackThenRetrySucceeds(int iteration)
    {
        // CR-034 generation cursor-last-write 外层循环 10/10：每个 DataRow 是独立干净库的完全隔离
        // 迭代；注入 cursor 写失败 → 12 表逐行整体回滚 + integrity ok；去掉触发器后同段重试成功。
        await using var database = await CreateDatabaseAsync();
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2"]);
        var segment = await BuildSegmentNextAsync(database, ops);
        await database.ExecuteAsync(
            "CREATE TRIGGER fail_cursor BEFORE INSERT ON replication_peer_cursors BEGIN SELECT RAISE(ABORT,'injected'); END");
        var before = await SnapshotAsync(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => ApplyAsync(database, segment));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), $"iteration={iteration}: cursor 末写失败必须 12 表逐行整体回滚。");
        Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"), $"iteration={iteration}: integrity 必须 ok。");

        await database.ExecuteAsync("DROP TRIGGER fail_cursor");
        var retry = await ApplyAsync(database, segment);
        Assert.AreEqual(ops.Count, retry.InsertedOperationCount, $"iteration={iteration}: 去掉触发器后同段重试成功。");
        Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), $"iteration={iteration}: 重试后节点物化。");
        Assert.AreEqual(ops.Count, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), $"iteration={iteration}: cursor 最后写。");
    }

    [TestMethod]
    public async Task FaultInjection_GenerationApply_AllSixWriteSurfaces_WholeSnapshotRollbackAndSameSegmentRetrySucceeds()
    {
        var faces = new (string Name, string Trigger, string TriggerName)[]
        {
            ("ops-insert", "CREATE TRIGGER fail_ops BEFORE INSERT ON replication_ops WHEN NEW.kind='replace_generation' BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_ops"),
            ("domain-delete", "CREATE TRIGGER fail_domain_delete BEFORE DELETE ON progress_nodes BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_domain_delete"),
            ("domain-insert", "CREATE TRIGGER fail_domain_insert BEFORE INSERT ON progress_nodes WHEN NEW.plan_generation_id!='' BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_domain_insert"),
            ("fv-write", "CREATE TRIGGER fail_fv BEFORE INSERT ON replication_field_versions WHEN NEW.tbl='progress_nodes' BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_fv"),
            ("audit-write", "CREATE TRIGGER fail_audit BEFORE INSERT ON edit_log WHEN NEW.source='c2c-v2' BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_audit"),
            ("conflict-write", "CREATE TRIGGER fail_conflict BEFORE INSERT ON sync_conflicts BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_conflict"),
            ("cursor-write", "CREATE TRIGGER fail_cursor BEFORE INSERT ON replication_peer_cursors BEGIN SELECT RAISE(ABORT,'injected'); END", "fail_cursor"),
        };

        foreach (var (name, trigger, triggerName) in faces)
        {
            await using var database = await CreateDatabaseAsync();
            byte[] segment;
            long expectedCursor;
            if (name == "conflict-write")
            {
                // 冲突写面必须走真实并发 marker 路径：先物化高 tuple winner，迟到 loser 触发冲突持久化。
                var winnerOps = ConcurrentReplacementOps(
                    GenerationHighTuple, ["n1", "n3"], DeviceHighTuple, 1, BatchIdB, "2", 1101);
                await ApplyAsync(database, ReplicationV2SegmentBuilder.BuildSegment(winnerOps));
                var loserOps = ConcurrentReplacementOps(
                    GenerationLowTuple, ["n1", "n2"], DeviceLowTuple, 1, BatchIdA, "", 1201);
                segment = ReplicationV2SegmentBuilder.BuildSegment(loserOps, fromRelaySeq: winnerOps.Count + 1);
                expectedCursor = winnerOps.Count + loserOps.Count;
            }
            else
            {
                if (name != "cursor-write")
                {
                    await SeedLegacyNodeAsync(database, "rx-a");
                }

                var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(Generation, ["n1", "n2"]);
                segment = await BuildSegmentNextAsync(database, ops);
                using (var cursorDocument = JsonDocument.Parse(segment))
                {
                    expectedCursor = cursorDocument.RootElement.GetProperty("to_relay_seq").GetInt64();
                }
            }

            await database.ExecuteAsync(trigger);
            var before = await SnapshotAsync(database.Path);

            await Assert.ThrowsExceptionAsync<SqliteException>(() => ApplyAsync(database, segment));

            CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), $"{name} 注入后必须 12 表逐行整体回滚。");
            Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"), $"{name} 后 integrity 必须 ok。");

            await database.ExecuteAsync("DROP TRIGGER " + triggerName);
            var retry = await ApplyAsync(database, segment);
            if (name == "conflict-write")
            {
                Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), "重试后 winner node set 不变。");
                Assert.AreEqual(1L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), "重试后真并发冲突落盘。");
                Assert.AreEqual("progress_nodes", await ScalarTextAsync(database.Path, "SELECT tbl FROM sync_conflicts"));
                Assert.AreEqual("$plan", await ScalarTextAsync(database.Path, "SELECT item_id FROM sync_conflicts"));
                Assert.AreEqual("$generation", await ScalarTextAsync(database.Path, "SELECT field FROM sync_conflicts"));
                Assert.AreEqual("00000000000000000000000000001101", await ScalarTextAsync(database.Path, "SELECT winner_op_id FROM sync_conflicts"), "冲突 winner 身份稳定。");
                Assert.AreEqual("00000000000000000000000000001201", await ScalarTextAsync(database.Path, "SELECT loser_op_id FROM sync_conflicts"), "冲突 loser 身份稳定。");
                Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field<>'$generation'"), "无字段冲突风暴。");
            }
            else
            {
                Assert.AreEqual(2L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes"), $"{name} 重试后节点物化。");
                Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sync_conflicts"), $"{name} 首次代 winner 无冲突。");
                Assert.AreEqual(
                    await ScalarTextAsync(database.Path, "SELECT op_id FROM replication_ops WHERE field='$generation' AND kind='replace_generation'"),
                    await EffectiveOpIdAsync(database.Path, "$plan", "$generation"),
                    $"{name} 重试后 marker FV 指向 marker op。");
            }

            Assert.AreEqual(expectedCursor, await ScalarLongAsync(database.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-abcdefgh'"), $"{name} 重试后 cursor 指向段尾（最后写）。");
        }
    }

    // ─────────────────────────── 阶段 E：CR-025 派生双拷对拍探针 ───────────────────────────

    private const string RealProbeSourceVariable = "CR034_REAL_PROBE_SOURCE";

    private sealed record ProbeSource(string Path, string Mode, string Sha256);

    /// <summary>定位仓库根。探针所有数据库都必须留在仓库内 ignored work\CR034，绝不进入系统 Temp。</summary>
    private static string ProbeRepositoryRoot()
    {
        foreach (var attribute in typeof(ReplicationV2GenerationTests).Assembly
                     .GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, "RepositoryRoot", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(attribute.Value)
                && File.Exists(System.IO.Path.Combine(attribute.Value, "SiteWindows.sln")))
            {
                return attribute.Value;
            }
        }

        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(System.IO.Path.Combine(directory.FullName, "SiteWindows.sln")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("无法从程序集元数据或测试进程目录定位 SiteWindows.sln 仓库根。");
    }

    private const string ProbeEndpointGeneration = "c0000000000000000000000000000003";

    /// <summary>探针工作目录：work\CR034\e-probes。所有 A/B 数据库只允许在独立子目录，绝不进系统 Temp。</summary>
    private static string ProbeWorkDirectory()
    {
        var work = System.IO.Path.Combine(ProbeRepositoryRoot(), "work", "CR034");
        var probes = System.IO.Path.Combine(work, "e-probes");
        Directory.CreateDirectory(probes);
        return probes;
    }

    /// <summary>
    /// 双模式数据源：默认在本次唯一 probe 目录创建可迁移的自包含 v1.1 数据库；只有显式设置
    /// CR034_REAL_PROBE_SOURCE 时才消费真实副本。真实路径必须是 work\CR034 下既有普通文件；
    /// 路径无效时硬失败，绝不回退到自包含模式。
    /// </summary>
    private static async Task<ProbeSource> PrepareProbeSourceAsync(string directory)
    {
        var repositoryRoot = ProbeRepositoryRoot();
        var workRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(repositoryRoot, "work", "CR034"));
        var requested = Environment.GetEnvironmentVariable(RealProbeSourceVariable);
        string sourcePath;
        string mode;

        if (!string.IsNullOrWhiteSpace(requested))
        {
            sourcePath = System.IO.Path.GetFullPath(
                System.IO.Path.IsPathRooted(requested)
                    ? requested
                    : System.IO.Path.Combine(repositoryRoot, requested));
            var workPrefix = workRoot.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                             + System.IO.Path.DirectorySeparatorChar;
            if (!sourcePath.StartsWith(workPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{RealProbeSourceVariable} 必须严格位于 {workRoot} 下，实际为 {sourcePath}。");
            }

            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException(
                    $"{RealProbeSourceVariable} 指定的真实探针副本不存在；禁止静默回退。", sourcePath);
            }

            AssertNoReparsePointsBetweenSourceAndWorkRoot(sourcePath, workRoot);

            mode = "real-work-copy";
        }
        else
        {
            sourcePath = System.IO.Path.Combine(directory, "self-contained-source-v11.db");
            await CreateSelfContainedProbeSourceAsync(sourcePath);
            mode = "self-contained";
        }

        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourcePath)));
        Console.WriteLine($"CR034_PROBE_SOURCE mode={mode} path={sourcePath} sha256={hash}");
        return new ProbeSource(sourcePath, mode, hash);
    }

    private static void AssertNoReparsePointsBetweenSourceAndWorkRoot(string sourcePath, string workRoot)
    {
        var source = new FileInfo(sourcePath);
        if ((source.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException($"{RealProbeSourceVariable} 不允许指向 reparse point：{sourcePath}。");
        }

        var expectedRoot = System.IO.Path.TrimEndingDirectorySeparator(workRoot);
        var directory = source.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"{RealProbeSourceVariable} 的祖先目录不允许是 reparse point：{directory.FullName}。");
            }

            if (string.Equals(
                    System.IO.Path.TrimEndingDirectorySeparator(directory.FullName),
                    expectedRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"{RealProbeSourceVariable} 无法证明位于 {workRoot} 下。");
    }

    /// <summary>直接在 work\CR034 的唯一 probe 目录创建代表性 v1.1 源库，供默认可移植模式迁移。</summary>
    private static async Task CreateSelfContainedProbeSourceAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=DELETE;
            CREATE TABLE items (
              id TEXT PRIMARY KEY, item_type TEXT NOT NULL, text TEXT NOT NULL DEFAULT '',
              photos TEXT NOT NULL DEFAULT '[]', created_at TEXT NOT NULL,
              created_by TEXT NOT NULL DEFAULT 'pc', site_area TEXT NOT NULL DEFAULT '',
              linked_node TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '[]',
              updated_at TEXT NOT NULL, status TEXT NOT NULL DEFAULT '',
              due_at TEXT NOT NULL DEFAULT '', due_updated_at TEXT NOT NULL DEFAULT '',
              priority TEXT NOT NULL DEFAULT '', owner TEXT NOT NULL DEFAULT '',
              assigner TEXT NOT NULL DEFAULT '', next_action TEXT NOT NULL DEFAULT '',
              needs_report INTEGER NOT NULL DEFAULT 0, result TEXT NOT NULL DEFAULT '',
              closed_at TEXT NOT NULL DEFAULT '', closed_by TEXT NOT NULL DEFAULT '',
              category TEXT NOT NULL DEFAULT '', severity TEXT NOT NULL DEFAULT '',
              rectify_photos TEXT NOT NULL DEFAULT '[]', biz_type TEXT NOT NULL DEFAULT '',
              source_kind TEXT NOT NULL DEFAULT '', planned_date TEXT NOT NULL DEFAULT '',
              archived INTEGER NOT NULL DEFAULT 0, promoted_to TEXT NOT NULL DEFAULT '',
              promoted_from TEXT NOT NULL DEFAULT '', origin_ref TEXT NOT NULL DEFAULT '',
              sync_rev INTEGER NOT NULL DEFAULT 0, pending_decision INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL);
            CREATE TABLE timeline (
              id INTEGER PRIMARY KEY AUTOINCREMENT, item_id TEXT NOT NULL,
              at TEXT NOT NULL, by_end TEXT NOT NULL, action TEXT NOT NULL,
              content TEXT NOT NULL DEFAULT '', FOREIGN KEY(item_id) REFERENCES items(id)
            );
            CREATE TABLE edit_log (
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL,
              source TEXT NOT NULL, tbl TEXT NOT NULL, item_id TEXT NOT NULL,
              field TEXT NOT NULL DEFAULT '', op TEXT NOT NULL DEFAULT 'update',
              old_value TEXT NOT NULL DEFAULT '', new_value TEXT NOT NULL DEFAULT '',
              result TEXT NOT NULL DEFAULT 'success'
            );
            CREATE TABLE sync_outbox (
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL,
              event TEXT NOT NULL, item_id TEXT NOT NULL,
              payload TEXT NOT NULL DEFAULT '{}', delivered INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE daily_logs (
              date TEXT PRIMARY KEY, front TEXT NOT NULL, sections TEXT NOT NULL,
              src_mtime REAL NOT NULL, imported_at TEXT NOT NULL
            );
            CREATE TABLE progress_nodes (
              id TEXT PRIMARY KEY, sequence TEXT NOT NULL DEFAULT '',
              title TEXT NOT NULL DEFAULT '', level1 TEXT NOT NULL DEFAULT '',
              unit TEXT NOT NULL DEFAULT '', workface TEXT NOT NULL DEFAULT '',
              hierarchy TEXT NOT NULL DEFAULT '', is_summary INTEGER NOT NULL DEFAULT 0,
              is_leaf INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT '',
              planned_start TEXT NOT NULL DEFAULT '', target_finish TEXT NOT NULL DEFAULT '',
              latest_progress TEXT NOT NULL DEFAULT '', actual_finish_date TEXT NOT NULL DEFAULT '',
              updated_at TEXT NOT NULL DEFAULT '', delay_reason TEXT NOT NULL DEFAULT '',
              impact_assessment TEXT NOT NULL DEFAULT '', recovery_action TEXT NOT NULL DEFAULT '',
              delay_note TEXT NOT NULL DEFAULT '', needs_report INTEGER NOT NULL DEFAULT 0,
              gantt TEXT NOT NULL DEFAULT '{}', source TEXT NOT NULL DEFAULT '{}'
            );
            INSERT INTO meta(k, v) VALUES('schema_version', '1.1');
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('probe-legacy', '0', '迁移前代表节点', '2026-08-08T08:00:00+08:00');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record ProbeMachine(string Path, string DeviceId);

    /// <summary>从显式真实副本或自包含 v1.1 源创建一台独立机器：迁移到当前 schema、设定独立 device 身份、
    /// 用真实年度导入 Writer 建立自己的 generation（完整 marker batch）。</summary>
    private static async Task<ProbeMachine> CreateProbeMachineAsync(
        string directory,
        string sourcePath,
        string name,
        string deviceId,
        string planJson)
    {
        var path = System.IO.Path.Combine(directory, name + ".db");
        File.Copy(sourcePath, path, overwrite: true);
        var factory = new SiteWindowsCoreFactory();
        await factory.CreateMigrator(path).MigrateAsync();

        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE meta SET v=$device WHERE k='device_id'";
            command.Parameters.AddWithValue("$device", deviceId);
            await command.ExecuteNonQueryAsync();
        }

        var jsonPath = System.IO.Path.Combine(directory, name + ".json");
        await File.WriteAllTextAsync(jsonPath, planJson);
        await factory.OpenProgressImportService(path).ImportYearlyPlanAsync(jsonPath);
        return new ProbeMachine(path, deviceId);
    }

    /// <summary>克隆一台已建立 generation 的机器（原样复制 db 文件）：克隆体与原体 op 身份完全一致。
    /// 正反到达顺序实验必须克隆同一初始态，不能独立重建（annual import 的 generation 是随机的）。</summary>
    private static async Task<ProbeMachine> CloneProbeMachineAsync(string directory, string name, ProbeMachine source)
    {
        var path = System.IO.Path.Combine(directory, name + ".db");
        File.Copy(source.Path, path, overwrite: true);
        var deviceId = await ScalarTextAsync(path, "SELECT v FROM meta WHERE k='device_id'");
        Assert.AreEqual(source.DeviceId, deviceId, "克隆体必须继承源机器身份。");
        return new ProbeMachine(path, deviceId);
    }

    /// <summary>把某台机器已落盘的全部 ops 读成 BuildOp 列表（原身份，含 marker 批与普通批）。</summary>
    private static async Task<IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp>> ReadStoredOpsAsync(string path)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops ORDER BY relay_seq
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ops.Add(new ReplicationV2SegmentBuilder.BuildOp(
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
                reader.GetString(11)));
        }

        return ops;
    }

    /// <summary>用真实 IReplicationV2MergeService 应用一个分段；返回 (结果, to_relay_seq)。</summary>
    private static async Task<(ReplicationV2ApplyResult Result, long ToRelaySeq)> ApplyProbeSegmentAsync(
        string path,
        string senderDeviceId,
        byte[] segment,
        long fromRelaySeq)
    {
        var fileName = ReplicationV2SegmentBuilder.BuildSegmentFileName(segment);
        var result = await new SiteWindowsCoreFactory().OpenReplicationV2MergeService(path)
            .ApplySegmentAsync(new ReplicationV2ApplyRequest(
                senderDeviceId,
                ProbeEndpointGeneration,
                fileName,
                fromRelaySeq,
                segment,
                DateTimeOffset.Parse("2026-08-11T13:00:00+08:00")));
        using var document = JsonDocument.Parse(segment);
        return (result, document.RootElement.GetProperty("to_relay_seq").GetInt64());
    }

    /// <summary>收敛状态比较：current generation、node set、每个节点的 21 个物理复制字段 +
    /// 物理 generation、每个节点的 $entity + 21 字段 FV（逐 op 指向）、marker FV、冲突 winner/loser 身份。
    /// 物理 oracle 只取自 winner marker 的精确 batch（marker + 声明节点/字段）：relayed retained
    /// 败代批与编辑批是审计/relay 证据，绝不进入物理收敛比较。$entity 无物理列，只按 FV/op 身份比较。
    /// marker 选择与到达顺序无关：必须恰有一个 marker 的 payload plan_generation_id 等于 expectedGeneration，
    /// 绝不按 First(field==$generation) 挑选。</summary>
    private static async Task AssertConvergedAsync(
        ProbeMachine machine,
        string expectedGeneration,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> winnerOps)
    {
        Assert.AreEqual(expectedGeneration, await ReadGenerationFromPathAsync(machine.Path), "current generation 必须等于 winner。");

        var matchingMarkers = winnerOps
            .Select(op => (Op: op, Generation: TryParseMarkerGeneration(op)))
            .Where(x => x.Generation is not null
                        && string.Equals(x.Generation, expectedGeneration, StringComparison.Ordinal))
            .ToArray();
        Assert.AreEqual(
            1,
            matchingMarkers.Length,
            $"必须恰有一个 marker 的 plan_generation_id 等于 expectedGeneration（实际 {matchingMarkers.Length} 个）。");
        var markerOp = matchingMarkers[0].Op;

        var winnerBatchOps = winnerOps
            .Where(op => string.Equals(op.BatchId, markerOp.BatchId, StringComparison.Ordinal))
            .ToArray();
        Assert.AreEqual(winnerBatchOps.Length, winnerBatchOps.DistinctBy(op => op.OpId).Count(), "winner batch 内 op_id 必须唯一。");

        var winnerNodes = JsonDocument.Parse(markerOp.ValueJson).RootElement
            .GetProperty("node_ids").EnumerateArray()
            .Select(element => element.GetString()!)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        // winner batch 精确结构：恰 1 marker；声明节点各恰 $entity + 21 字段（锚值=expectedGeneration）；
        // 集合外 op 只能是 $entity/delete。
        Assert.AreEqual(1, winnerBatchOps.Count(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal)), "winner batch 恰一个 marker。");
        var declared = winnerNodes.ToHashSet(StringComparer.Ordinal);
        foreach (var op in winnerBatchOps.Where(op => !declared.Contains(op.ItemId)))
        {
            if (string.Equals(op.ItemId, "$plan", StringComparison.Ordinal))
            {
                // marker 冻结四元组逐项精确断言：progress_nodes/$plan/$generation/replace_generation。
                Assert.AreEqual("progress_nodes", op.Table, "$plan op 必须是 progress_nodes。");
                Assert.AreEqual("$plan", op.ItemId, "$plan op item_id 必须精确。");
                Assert.AreEqual("$generation", op.Field, "$plan op 只允许 marker。");
                Assert.AreEqual("replace_generation", op.Kind, "$plan op 只允许 marker。");
                continue;
            }

            Assert.AreEqual("$entity", op.Field, $"集合外 op {op.ItemId} 只能是 $entity/delete。");
            Assert.AreEqual("delete", op.Kind, $"集合外 op {op.ItemId} 只能是 $entity/delete。");
        }

        foreach (var nodeId in winnerNodes)
        {
            var nodeOps = winnerBatchOps.Where(op => string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)).ToArray();
            Assert.AreEqual(22, nodeOps.Length, $"{nodeId} 恰 $entity + 21 字段。");
            Assert.AreEqual(1, nodeOps.Count(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal)), $"{nodeId} 恰一个 $entity。");
            Assert.AreEqual(1, nodeOps.Count(op => string.Equals(op.Field, "plan_generation_id", StringComparison.Ordinal)), $"{nodeId} 恰一个 generation 锚。");
            foreach (var field in AllNodeFields)
            {
                Assert.AreEqual(1, nodeOps.Count(op => string.Equals(op.Field, field, StringComparison.Ordinal)), $"{nodeId}.{field} 恰一个 set。");
            }

            var anchor = nodeOps.Single(op => string.Equals(op.Field, "plan_generation_id", StringComparison.Ordinal));
            using (var anchorDocument = JsonDocument.Parse(anchor.ValueJson))
            {
                Assert.AreEqual(expectedGeneration, anchorDocument.RootElement.GetString(), $"{nodeId} 锚值 = expectedGeneration。");
            }
        }

        var nodes = await ScalarTextAsync(machine.Path, "SELECT group_concat(id, ',') FROM (SELECT id FROM progress_nodes ORDER BY id)");
        CollectionAssert.AreEqual(winnerNodes, nodes.Split(',', StringSplitOptions.RemoveEmptyEntries), "node set 等于 winner marker 声明集合。");
        foreach (var nodeId in winnerNodes)
        {
            var row = await ReadNodeRowAsync(machine.Path, nodeId);
            Assert.AreEqual(expectedGeneration, row["plan_generation_id"], $"{nodeId} 物理 generation = winner。");
            foreach (var op in winnerBatchOps.Where(op => string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)))
            {
                Assert.AreEqual(op.OpId, await EffectiveOpIdAsync(machine.Path, nodeId, op.Field), $"{nodeId}.{op.Field} FV 指向 winner batch op。");
                if (!string.Equals(op.Field, "$entity", StringComparison.Ordinal))
                {
                    // journal 的 value_json 是 GetRawText（非 ASCII 转义）；物理行是真实文本。
                    // 字符串值解析回真实文本再比较，避免转义形式误判。
                    var element = JsonDocument.Parse(op.ValueJson).RootElement;
                    var expectedValue = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
                    Assert.AreEqual(expectedValue, row[op.Field], $"{nodeId}.{op.Field} 21 字段逐值。");
                }
            }
        }

        Assert.AreEqual(markerOp.OpId, await EffectiveOpIdAsync(machine.Path, "$plan", "$generation"), "marker FV 指向 winner marker op。");
        Assert.AreEqual(1L, await ScalarLongAsync(machine.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field='$generation'"), "恰一条 $generation 冲突。");
        Assert.AreEqual(0L, await ScalarLongAsync(machine.Path, "SELECT COUNT(*) FROM sync_conflicts WHERE field<>'$generation'"), "无节点字段冲突风暴。");
        Assert.AreEqual("ok", await ScalarTextAsync(machine.Path, "PRAGMA integrity_check"), "收敛后 integrity 必须 ok。");
    }

    /// <summary>解析 marker 载荷的 plan_generation_id；非 marker/非法载荷返回 null。只用于 oracle marker 精确匹配。
    /// marker 候选必须精确匹配冻结四元组（progress_nodes/$plan/$generation/replace_generation）后才解析载荷。</summary>
    private static string? TryParseMarkerGeneration(ReplicationV2SegmentBuilder.BuildOp op)
    {
        if (!string.Equals(op.Table, "progress_nodes", StringComparison.Ordinal)
            || !string.Equals(op.ItemId, "$plan", StringComparison.Ordinal)
            || !string.Equals(op.Field, "$generation", StringComparison.Ordinal)
            || !string.Equals(op.Kind, "replace_generation", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(op.ValueJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("plan_generation_id", out var generation)
                || generation.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return generation.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string> ReadGenerationFromPathAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        return await SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(connection, transaction, CancellationToken.None)
               ?? throw new InvalidOperationException("current generation 缺失。");
    }

    [TestMethod]
    public async Task TwoCopyProbe_RealRestoredDbConcurrentGenerations_ForwardAndReverseArrivalConvergeIdentically()
    {
        // 从 CR-025 派生的真实副本建立 A/B 两台机器，各自经年度导入建立不同并发 generation
        // （同 lv=1、空 base marker，winner 由冻结 tuple 决定，与 generation 字符串无关）。
        // 正反到达顺序（pair F：B 段先到 A；pair R：A 段先到 B）后，四台机器必须收敛到
        // 同一 current generation、同一 node set、同一 21 字段与 field versions。
        var directory = System.IO.Path.Combine(ProbeWorkDirectory(), "e-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var probeSource = await PrepareProbeSourceAsync(directory);
            const string planA = """
                [{"id":"pa-001","sequence":"1","title":"A标段一","level1":"主项A","unit":"一工区","workface":"面A",
                  "hierarchy":"1","is_summary":1,"is_leaf":0,"status":"进行中","planned_start":"2026-01-01",
                  "target_finish":"2026-06-30","latest_progress":"45%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"a1"},"source":{"f":"plan-a"}},
                 {"id":"pa-002","sequence":"2","title":"A标段二","level1":"主项A","unit":"一工区","workface":"面B",
                  "hierarchy":"2","is_summary":0,"is_leaf":1,"status":"未开始","planned_start":"2026-02-01",
                  "target_finish":"2026-07-31","latest_progress":"0%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":0,"gantt":{"s":"a2"},"source":{"f":"plan-a"}},
                 {"id":"pshared","sequence":"3","title":"A共享值","level1":"共用","unit":"二工区","workface":"面C",
                  "hierarchy":"3","is_summary":0,"is_leaf":0,"status":"进行中","planned_start":"2026-03-01",
                  "target_finish":"2026-08-31","latest_progress":"60%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"ashared"},"source":{"f":"plan-a"}}]
                """;
            const string planB = """
                [{"id":"pb-001","sequence":"1","title":"B标段一","level1":"主项B","unit":"三工区","workface":"面X",
                  "hierarchy":"1","is_summary":1,"is_leaf":0,"status":"进行中","planned_start":"2026-01-01",
                  "target_finish":"2026-06-30","latest_progress":"10%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"b1"},"source":{"f":"plan-b"}},
                 {"id":"pb-002","sequence":"2","title":"B标段二","level1":"主项B","unit":"三工区","workface":"面Y",
                  "hierarchy":"2","is_summary":0,"is_leaf":1,"status":"未开始","planned_start":"2026-02-01",
                  "target_finish":"2026-07-31","latest_progress":"0%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":0,"gantt":{"s":"b2"},"source":{"f":"plan-b"}},
                 {"id":"pshared","sequence":"3","title":"B共享值","level1":"共用","unit":"四工区","workface":"面Z",
                  "hierarchy":"3","is_summary":0,"is_leaf":0,"status":"进行中","planned_start":"2026-03-01",
                  "target_finish":"2026-08-31","latest_progress":"80%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"bshared"},"source":{"f":"plan-b"}}]
                """;

            // 一次性建立确定性的 A/B 初始态（各自一个真实并发 generation，annual import 随机 ID）。
            // A 用高 device tuple（冻结总序更高者胜），B 用低 tuple → A 恒胜，与 generation 字符串无关。
            var sourceA = await CreateProbeMachineAsync(directory, probeSource.Path, "machine-a", "pc-zzzzzzzz", planA);
            var sourceB = await CreateProbeMachineAsync(directory, probeSource.Path, "machine-b", "pc-aaaaaaaa", planB);
            Assert.IsTrue(string.CompareOrdinal(sourceB.DeviceId, sourceA.DeviceId) < 0, "B 的 device tuple 必须低于 A，winner 由冻结总序决定。");

            var generationA = await ReadGenerationFromPathAsync(sourceA.Path);
            var generationB = await ReadGenerationFromPathAsync(sourceB.Path);
            Assert.AreNotEqual(generationA, generationB, "A/B 必须建立不同 generation。");
            Assert.AreEqual("", await ScalarTextAsync(sourceA.Path, "SELECT base_op_id FROM replication_ops WHERE kind='replace_generation'"), "A marker 空 base（首代）。");
            Assert.AreEqual("", await ScalarTextAsync(sourceB.Path, "SELECT base_op_id FROM replication_ops WHERE kind='replace_generation'"), "B marker 空 base（首代）。");
            Assert.AreEqual("1", await ScalarTextAsync(sourceA.Path, "SELECT logical_version FROM replication_ops WHERE kind='replace_generation'"), "A marker lv=1。");
            Assert.AreEqual("1", await ScalarTextAsync(sourceB.Path, "SELECT logical_version FROM replication_ops WHERE kind='replace_generation'"), "B marker lv=1。");

            var aOps = await ReadStoredOpsAsync(sourceA.Path);
            var bOps = await ReadStoredOpsAsync(sourceB.Path);

            // 克隆已建立的初始态 → 正反两对：四个副本共享完全相同的 op 身份/generation。
            var a1 = await CloneProbeMachineAsync(directory, "machine-a1", sourceA);
            var b1 = await CloneProbeMachineAsync(directory, "machine-b1", sourceB);
            var a2 = await CloneProbeMachineAsync(directory, "machine-a2", sourceA);
            var b2 = await CloneProbeMachineAsync(directory, "machine-b2", sourceB);

            // pair F（正序）：B 段先到 A1，A 段后到 B1。
            var f1 = await ApplyProbeSegmentAsync(a1.Path, b1.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(bOps, deviceId: b1.DeviceId, generation: ProbeEndpointGeneration), 1);
            var f2 = await ApplyProbeSegmentAsync(b1.Path, a1.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(aOps, deviceId: a1.DeviceId, generation: ProbeEndpointGeneration), 1);
            Assert.AreEqual(bOps.Count, f1.Result.RetainedStaleCount, "A1 上 B 段全部 retained_stale（败代）。");
            Assert.AreEqual(aOps.Count, f2.Result.InsertedOperationCount, "B1 上 A 段首见全部落盘。");

            // pair R（反序）：A 段先到 B2，B 段后到 A2。
            var r1 = await ApplyProbeSegmentAsync(b2.Path, a1.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(aOps, deviceId: a1.DeviceId, generation: ProbeEndpointGeneration), 1);
            var r2 = await ApplyProbeSegmentAsync(a2.Path, b1.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(bOps, deviceId: b1.DeviceId, generation: ProbeEndpointGeneration), 1);
            Assert.AreEqual(aOps.Count, r1.Result.InsertedOperationCount, "B2 上 A 段首见全部落盘。");
            Assert.AreEqual(bOps.Count, r2.Result.RetainedStaleCount, "A2 上 B 段全部 retained_stale（败代）。");

            // 四台机器收敛到同一 winner 状态：克隆共享相同 op 身份，统一以 aOps 为 FV 期望。
            foreach (var machine in new[] { a1, b1, a2, b2 })
            {
                await AssertConvergedAsync(machine, generationA, aOps);
            }

            Assert.AreNotEqual(generationA, generationB, "败代 generation 与 winner 不同（identity 随机，不做字符串比较）。");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task TwoCopyProbe_LoserOfflineOldGenerationEdits_DoNotResurrect_WinnerEditViaThirdPartyRelayPreservesIdentity()
    {
        // 真实 CR-025 派生副本：
        // 1) loser（B）离线旧代 update/create/delete 经真实 writer 产生，winner（A）已建立后送达 →
        //    全部 retained_stale，不复活任何行/tombstone/FV；解析出的 operation_generation 精确等于败代。
        // 2) winner 代普通 edit 经第三方 relay → 接收端逐字段保留原身份并应用。
        var directory = System.IO.Path.Combine(ProbeWorkDirectory(), "e-probe2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var probeSource = await PrepareProbeSourceAsync(directory);
            const string planA = """
                [{"id":"pa-001","sequence":"1","title":"A标段一","level1":"主项A","unit":"一工区","workface":"面A",
                  "hierarchy":"1","is_summary":1,"is_leaf":0,"status":"进行中","planned_start":"2026-01-01",
                  "target_finish":"2026-06-30","latest_progress":"45%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"a1"},"source":{"f":"plan-a"}}]
                """;
            const string planB = """
                [{"id":"pb-001","sequence":"1","title":"B标段一","level1":"主项B","unit":"三工区","workface":"面X",
                  "hierarchy":"1","is_summary":1,"is_leaf":0,"status":"进行中","planned_start":"2026-01-01",
                  "target_finish":"2026-06-30","latest_progress":"10%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":1,"gantt":{"s":"b1"},"source":{"f":"plan-b"}},
                 {"id":"pb-002","sequence":"2","title":"B标段二","level1":"主项B","unit":"三工区","workface":"面Y",
                  "hierarchy":"2","is_summary":0,"is_leaf":1,"status":"未开始","planned_start":"2026-02-01",
                  "target_finish":"2026-07-31","latest_progress":"0%","actual_finish_date":"",
                  "delay_reason":"","impact_assessment":"","recovery_action":"","delay_note":"",
                  "needs_report":0,"gantt":{"s":"b2"},"source":{"f":"plan-b"}}]
                """;

            var winner = await CreateProbeMachineAsync(directory, probeSource.Path, "machine-win", "pc-zzzzzzzz", planA);
            var loser = await CreateProbeMachineAsync(directory, probeSource.Path, "machine-los", "pc-aaaaaaaa", planB);
            var winnerGeneration = await ReadGenerationFromPathAsync(winner.Path);
            var loserGeneration = await ReadGenerationFromPathAsync(loser.Path);
            Assert.AreNotEqual(winnerGeneration, loserGeneration);

            // 显式保留 winner 本机原始 generation batch（在败代批/离线编辑送达之前），
            // 收敛 oracle 只消费该原始批；后续完整 winnerBatch 仍全部走 wire 覆盖 retained/duplicate/relay。
            var winnerGenerationBatch = await ReadStoredOpsAsync(winner.Path);
            Assert.AreEqual(
                1,
                winnerGenerationBatch.Count(op => string.Equals(op.Field, "$generation", StringComparison.Ordinal)),
                "winner 原始 generation batch 恰一个 marker。");

            // loser 的完整 generation batch 先送达 winner（作为败代证据 retained），winner 尚未反向送达。
            var loserBatch = await ReadStoredOpsAsync(loser.Path);
            var arrived = await ApplyProbeSegmentAsync(winner.Path, loser.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(loserBatch, deviceId: loser.DeviceId, generation: ProbeEndpointGeneration), 1);
            Assert.AreEqual(loserBatch.Count, arrived.Result.RetainedStaleCount, "败代 marker batch 全部 retained。");
            Assert.AreEqual(1, arrived.Result.Conflicts.Count, "恰一条 $generation 冲突。");

            // loser 离线旧代普通操作：update（既有 B 节点）、create（AddLocalNodeAsync 带 B 锚）、delete。
            var writer = new SiteWindowsCoreFactory().OpenProgressNodeWriter(loser.Path);
            await writer.UpdateNodeAsync("pb-001", new ProgressNodePatch { LatestProgress = "77%" });
            await writer.AddLocalNodeAsync(new ProgressNodeDraft { Id = "pb-new", Sequence = "9", Title = "离线新建", Status = "未开始" });
            await writer.DeleteNodeAsync("pb-002");

            var opsBeforeOffline = await ScalarLongAsync(loser.Path, "SELECT COUNT(*) FROM replication_ops");
            var edits = (await ReadStoredOpsAsync(loser.Path)).Skip(loserBatch.Count).ToArray();
            Assert.AreEqual(24, edits.Length, "离线编辑恰 24 个 op：update 1 + create 批（$entity+锚+20 字段）22 + delete 1。");
            Assert.AreEqual(opsBeforeOffline, loserBatch.Count + edits.Length, "离线编辑已落 loser 盘。");

            var nodesBefore = await TableRowsAsync(winner.Path, "progress_nodes");
            var tombstonesBefore = await TableRowsAsync(winner.Path, "tombstones");
            var fvsBefore = await TableRowsAsync(winner.Path, "replication_field_versions");
            var conflictsBefore = await TableRowsAsync(winner.Path, "sync_conflicts");
            var opsBefore = await ScalarLongAsync(winner.Path, "SELECT COUNT(*) FROM replication_ops");
            var auditBefore = await ScalarLongAsync(winner.Path, "SELECT COUNT(*) FROM edit_log");

            var editSegment = ReplicationV2SegmentBuilder.BuildSegment(edits, fromRelaySeq: arrived.ToRelaySeq + 1, deviceId: loser.DeviceId, generation: ProbeEndpointGeneration);
            var relayed = await ApplyProbeSegmentAsync(winner.Path, loser.DeviceId, editSegment, arrived.ToRelaySeq + 1);
            Assert.AreEqual(edits.Length, relayed.Result.InsertedOperationCount, "离线编辑 op 全部首见落盘（复制/审计证据）。");
            Assert.AreEqual(edits.Length, relayed.Result.RetainedStaleCount, "离线编辑全部 retained_stale（不得物化）。");
            Assert.AreEqual(0, relayed.Result.Conflicts.Count, "离线编辑不得制造新冲突。");

            // 旧代编辑不复活：winner 的 domain/tombstone/FV/冲突逐行不变。
            CollectionAssert.AreEqual(nodesBefore, await TableRowsAsync(winner.Path, "progress_nodes"), "旧代 update/create/delete 不得改变 winner 节点。");
            CollectionAssert.AreEqual(tombstonesBefore, await TableRowsAsync(winner.Path, "tombstones"), "旧代 delete 不得写 tombstone。");
            CollectionAssert.AreEqual(fvsBefore, await TableRowsAsync(winner.Path, "replication_field_versions"), "旧代编辑不得推进 FV。");
            CollectionAssert.AreEqual(conflictsBefore, await TableRowsAsync(winner.Path, "sync_conflicts"), "冲突证据不变。");
            Assert.AreEqual(opsBefore + edits.Length, await ScalarLongAsync(winner.Path, "SELECT COUNT(*) FROM replication_ops"), "只有编辑 op 落盘。");
            Assert.AreEqual(auditBefore + edits.Length, await ScalarLongAsync(winner.Path, "SELECT COUNT(*) FROM edit_log"), "每条编辑 op 一条审计。");
            Assert.AreEqual(
                arrived.ToRelaySeq + edits.Length,
                await ScalarLongAsync(winner.Path, $"SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='{loser.DeviceId}'"),
                "cursor 最后写（败代段尾 + 编辑 op 数）。");

            // 逐 op 证明 operation_generation 精确等于败代（base 链穿越已 retained 的败代批）。
            foreach (var edit in edits)
            {
                Assert.AreEqual(loserGeneration, await ResolveGenerationOnPathAsync(winner.Path, edit.OpId), $"编辑 op {edit.OpId} 归属败代。");
            }

            // winner 段送达 loser → loser 收敛；随后 winner 普通 edit 经第三方 relay 回 loser。
            // winner 已存 ops = 本机批 + 败代 retained 批 + 编辑批；后两者在 loser 是既有重复（Skipped）。
            var winnerBatch = await ReadStoredOpsAsync(winner.Path);
            var converge = await ApplyProbeSegmentAsync(loser.Path, winner.DeviceId, ReplicationV2SegmentBuilder.BuildSegment(winnerBatch, deviceId: winner.DeviceId, generation: ProbeEndpointGeneration), 1);
            Assert.AreEqual(
                winnerBatch.Count - loserBatch.Count - edits.Length,
                converge.Result.InsertedOperationCount,
                "loser 上只有 winner 本机 ops 首见落盘（败代批与编辑批为既有重复）。");
            Assert.AreEqual(
                loserBatch.Count + edits.Length,
                converge.Result.DuplicateOperationCount,
                "loser 上败代批与编辑批全部按原身份 Skipped（不重复物化）。");
            Assert.AreEqual(
                winnerBatch.Count,
                converge.Result.InsertedOperationCount + converge.Result.DuplicateOperationCount,
                "收敛段全量 op 覆盖（首见 + 重复 = 段内 op 总数）。");
            await AssertConvergedAsync(loser, winnerGeneration, winnerGenerationBatch);

            var opsBeforeEdit = await ScalarLongAsync(winner.Path, "SELECT COUNT(*) FROM replication_ops");
            await new SiteWindowsCoreFactory().OpenProgressNodeWriter(winner.Path)
                .UpdateNodeAsync("pa-001", new ProgressNodePatch { Status = "已闭环" });
            var editOps = (await ReadStoredOpsAsync(winner.Path)).Skip((int)opsBeforeEdit).ToArray();
            Assert.AreEqual(1, editOps.Length, "winner 单字段 edit 恰 1 个 op。");

            const string relayDevice = "pc-r0000003";
            var relaySegment = ReplicationV2SegmentBuilder.BuildSegment(editOps, deviceId: relayDevice, generation: ProbeEndpointGeneration);
            var relayedResult = await ApplyProbeSegmentAsync(loser.Path, relayDevice, relaySegment, 1);
            Assert.AreEqual(1, relayedResult.Result.InsertedOperationCount, "第三方 relay 的原身份 op 首见落盘。");
            Assert.AreEqual(0, relayedResult.Result.RetainedStaleCount, "winner 代 edit 必须应用。");

            // 身份逐字段不变：op_id/origin/batch/tbl/item/field/kind/value/lv/base/created_at 全等。
            var storedOnWinner = (await ReadStoredOpsAsync(winner.Path)).Single(op => op.OpId == editOps[0].OpId);
            var storedOnLoser = (await ReadStoredOpsAsync(loser.Path)).Single(op => op.OpId == editOps[0].OpId);
            Assert.AreEqual(storedOnWinner.OpId, storedOnLoser.OpId);
            Assert.AreEqual(storedOnWinner.OriginDeviceId, storedOnLoser.OriginDeviceId);
            Assert.AreEqual(storedOnWinner.OriginSeq, storedOnLoser.OriginSeq);
            Assert.AreEqual(storedOnWinner.BatchId, storedOnLoser.BatchId);
            Assert.AreEqual(storedOnWinner.Table, storedOnLoser.Table);
            Assert.AreEqual(storedOnWinner.ItemId, storedOnLoser.ItemId);
            Assert.AreEqual(storedOnWinner.Field, storedOnLoser.Field);
            Assert.AreEqual(storedOnWinner.Kind, storedOnLoser.Kind);
            Assert.AreEqual(storedOnWinner.ValueJson, storedOnLoser.ValueJson);
            Assert.AreEqual(storedOnWinner.LogicalVersion, storedOnLoser.LogicalVersion);
            Assert.AreEqual(storedOnWinner.BaseOpId, storedOnLoser.BaseOpId);
            Assert.AreEqual(storedOnWinner.CreatedAt, storedOnLoser.CreatedAt);

            Assert.AreEqual("已闭环", await ScalarTextAsync(loser.Path, "SELECT status FROM progress_nodes WHERE id='pa-001'"), "relay 后 loser 业务行生效。");
            Assert.AreEqual(editOps[0].OpId, await EffectiveOpIdAsync(loser.Path, "pa-001", "status"), "FV 指向 relay op。");
            Assert.AreEqual(1L, await ScalarLongAsync(loser.Path, "SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id='pc-r0000003'"), "relay peer cursor=1。");
            Assert.AreEqual("ok", await ScalarTextAsync(winner.Path, "PRAGMA integrity_check"), "winner integrity ok。");
            Assert.AreEqual("ok", await ScalarTextAsync(loser.Path, "PRAGMA integrity_check"), "loser integrity ok。");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string?> ResolveGenerationOnPathAsync(string path, string opId)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync(), $"op {opId} 必须存在。");
        var op = new ValidatedV2Operation(
            0,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            JsonDocument.Parse(reader.GetString(8)).RootElement.Clone(),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11));
        return await SqliteReplicationV2GenerationResolver.ResolveOperationGenerationAsync(
            connection, transaction, op, CancellationToken.None);
    }
}
