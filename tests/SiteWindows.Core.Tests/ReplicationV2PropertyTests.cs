using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-032 §8.3：设计 15 §4.7 属性套件。固定种子可复现；每库独立的合法连续段流。</summary>
[TestClass]
public sealed class ReplicationV2PropertyTests
{
    private const string PeerA = "pc-abcdefgh";
    private const string GenerationA = "a0000000000000000000000000000001";
    private const int Seed = 20260811;

    [TestMethod]
    public async Task DeliveryOrder_ForwardReverseAndRandomConverge()
    {
        // 同一发布者历史 = 建行批 + owner/text 的若干并发版本；三种投递顺序收敛到同一有效寄存器。
        var created = BuildItemCreate("p-item", 1, 100);
        var ownerVersions = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var textVersions = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var random = new Random(Seed);
        var ownerOps = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var textOps = new List<ReplicationV2SegmentBuilder.BuildOp>();
        for (var index = 0; index < 8; index++)
        {
            ownerOps.Add(ReplicationV2SegmentBuilder.SetOp(
                OpId(200 + index), "items", "p-item", "owner", $"\"业主{index}\"",
                logicalVersion: 10 + index, baseOpId: created.FieldOpIds["owner"], originSeq: 300 + index));
        }

        for (var index = 0; index < 4; index++)
        {
            textOps.Add(ReplicationV2SegmentBuilder.SetOp(
                OpId(300 + index), "items", "p-item", "text", $"\"正文{index}\"",
                logicalVersion: 20 + index, baseOpId: created.FieldOpIds["text"], originSeq: 400 + index));
        }

        var expectedOwner = ownerOps[^1];
        var expectedText = textOps[^1];

        // 顺序 A：创建、owner 升序、text 升序。
        var databaseA = await CreateDatabaseAsync();
        await DeliverSequencesAsync(databaseA, created.Ops, ownerOps, textOps);
        var effectiveA = await EffectiveRegistersAsync(databaseA.Path);

        // 顺序 B：反向（owner 降序、text 降序）。
        var databaseB = await CreateDatabaseAsync();
        await DeliverSequencesAsync(databaseB, created.Ops, ownerOps.AsEnumerable().Reverse().ToList(), textOps.AsEnumerable().Reverse().ToList());
        var effectiveB = await EffectiveRegistersAsync(databaseB.Path);

        // 顺序 C：固定种子随机排列（每个库的段仍然各自连续编号）。
        var databaseC = await CreateDatabaseAsync();
        var mixed = new List<ReplicationV2SegmentBuilder.BuildOp>();
        mixed.AddRange(ownerOps);
        mixed.AddRange(textOps);
        var shuffled = mixed.OrderBy(_ => random.Next()).ToList();
        await DeliverMixedAsync(databaseC, created.Ops, shuffled);
        var effectiveC = await EffectiveRegistersAsync(databaseC.Path);

        Assert.AreEqual(expectedOwner.OpId, effectiveA["owner"], "forward 必须收敛到全序最大者。");
        Assert.AreEqual(expectedOwner.OpId, effectiveB["owner"], "reverse 必须收敛到同一 winner。");
        Assert.AreEqual(expectedOwner.OpId, effectiveC["owner"], "随机顺序必须收敛到同一 winner。");
        Assert.AreEqual(expectedText.OpId, effectiveA["text"]);
        Assert.AreEqual(expectedText.OpId, effectiveB["text"]);
        Assert.AreEqual(expectedText.OpId, effectiveC["text"]);
        Assert.AreEqual("业主7", await ScalarTextAsync(databaseC.Path, "SELECT owner FROM items WHERE id='p-item'"));
        Assert.AreEqual("正文3", await ScalarTextAsync(databaseC.Path, "SELECT text FROM items WHERE id='p-item'"));
    }

    [TestMethod]
    public async Task ReplayAcrossServiceReopen_IsIdempotent()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("r-item", 1, 100);
        await ApplySegmentAsync(database, created.Ops, 1);

        var edit = new[] { ReplicationV2SegmentBuilder.SetOp(OpId(400), "items", "r-item", "status", "\"跟进中\"", logicalVersion: 2, baseOpId: created.FieldOpIds["status"], originSeq: 500) };
        var segment = ReplicationV2SegmentBuilder.BuildSegment(edit, fromRelaySeq: 33);
        await ApplySegmentAsync(database, edit, 33);

        // 每次调用都新建 service（模拟进程重启）。
        for (var index = 0; index < 10; index++)
        {
            var result = await ApplySegmentAsync(database, edit, 33);
            Assert.IsTrue(result.Skipped, "重启后重放必须 Skipped。");
            Assert.AreEqual(0, result.InsertedOperationCount);
        }

        Assert.AreEqual(33, await CountAsync(database.Path, "replication_ops"), "建行批 32 + 编辑 1。");
        Assert.AreEqual(33, await CountAsync(database.Path, "edit_log"), "重放不得新增审计。");
    }

    [TestMethod]
    public async Task ProgressLockSentinels_HaveZeroInfluence()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at, locked, locked_at, locked_by) VALUES('pn-1', '1', '节点', '2026-08-11T08:00:00+08:00', 1, '2026-08-11T08:00:00+08:00', 'pc-abcdefgh')");

        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "pn-1", "status", "\"进行中\"", originSeq: 200),
        ]);
        var result = await ApplySegmentAsync(database, new[] { ReplicationV2SegmentBuilder.SetOp(OpId(1), "progress_nodes", "pn-1", "status", "\"进行中\"", originSeq: 200) }, 1);

        Assert.AreEqual(1, result.AppliedRegisterCount);
        Assert.AreEqual("进行中", await ScalarTextAsync(database.Path, "SELECT status FROM progress_nodes WHERE id='pn-1'"));
        Assert.AreEqual(1, await ScalarLongAsync(database.Path, "SELECT locked FROM progress_nodes WHERE id='pn-1'"), "locked 不得被清。");
        Assert.AreEqual("pc-abcdefgh", await ScalarTextAsync(database.Path, "SELECT locked_by FROM progress_nodes WHERE id='pn-1'"));
    }

    [TestMethod]
    public async Task Phone03Path_RemainsIndependentOfV2Activity()
    {
        await using var database = await CreateDatabaseAsync();
        var created = BuildItemCreate("v2-item", 1, 100);
        await ApplySegmentAsync(database, created.Ops, 1);

        // v2 活动之后，phone 03 摄取仍按既有契约工作。
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/待办/上行.json", """
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-11T10:00:00+08:00",
              "items": [{
                "id": "sj-phone-1",
                "item_type": "task",
                "text": "手机事项",
                "status": "跟进中"
              }],
              "recent_closed": []
            }
            """);
        var sync = new SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());
        var result = await sync.IngestAsync();

        Assert.AreEqual(1, result.Inserted);
        Assert.AreEqual("手机事项", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='sj-phone-1'"));
        Assert.AreEqual("跟进中", await ScalarTextAsync(database.Path, "SELECT sj_last_status FROM items WHERE id='sj-phone-1'"));
        Assert.AreEqual("跟进中", await ScalarTextAsync(database.Path, "SELECT status FROM items WHERE id='sj-phone-1'"));
        Assert.AreEqual("FOLLOW_UP", await ScalarTextAsync(database.Path, "SELECT canonical_status FROM items WHERE id='sj-phone-1'"));
    }

    [TestMethod]
    public async Task TwoCopiesRelaySameThirdPartyOperation_IdentityUnchangedAndNoLoop()
    {
        await using var databaseA = await CreateDatabaseAsync();
        await using var databaseB = await CreateDatabaseAsync();

        // A 与 B 各收到建行批 + 同一第三方 owner 编辑（wire relay 各自从 1 连续）。
        var created = BuildItemCreate("relay-item", 1, 100);
        await ApplySegmentAsync(databaseA, created.Ops, 1);
        await ApplySegmentAsync(databaseB, created.Ops, 1);

        var edit = new[] { ReplicationV2SegmentBuilder.SetOp(OpId(700), "items", "relay-item", "owner", "\"第三方\"", logicalVersion: 5, baseOpId: created.FieldOpIds["owner"], originSeq: 900) };
        await ApplySegmentAsync(databaseA, edit, 33);
        await ApplySegmentAsync(databaseB, edit, 33);

        var opsA = await ReadOpsAsync(databaseA.Path);
        var opsB = await ReadOpsAsync(databaseB.Path);
        var editA = opsA.Single(op => op.OpId == OpId(700));
        var editB = opsB.Single(op => op.OpId == OpId(700));

        Assert.AreEqual(editA.OpId, editB.OpId);
        Assert.AreEqual(editA.OriginDeviceId, editB.OriginDeviceId);
        Assert.AreEqual(editA.OriginSeq, editB.OriginSeq);
        Assert.AreEqual(editA.BatchId, editB.BatchId);
        Assert.AreEqual(editA.Tbl, editB.Tbl);
        Assert.AreEqual(editA.ItemId, editB.ItemId);
        Assert.AreEqual(editA.Field, editB.Field);
        Assert.AreEqual(editA.Kind, editB.Kind);
        Assert.AreEqual(editA.ValueJson, editB.ValueJson);
        Assert.AreEqual(editA.LogicalVersion, editB.LogicalVersion);
        Assert.AreEqual(editA.BaseOpId, editB.BaseOpId);
        Assert.AreEqual(editA.CreatedAt, editB.CreatedAt, "中继不得改变不可变身份。");
        Assert.AreEqual(1, opsA.Count(op => op.OpId == OpId(700)), "不得产生重复/环路行。");
        Assert.AreEqual(1, opsB.Count(op => op.OpId == OpId(700)));
    }

    private static async Task DeliverSequencesAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> create,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> owners,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> texts)
    {
        await ApplySegmentAsync(database, create, 1);
        var from = create.Count + 1;
        foreach (var op in owners)
        {
            await ApplySegmentAsync(database, new[] { op }, from);
            from++;
        }

        foreach (var op in texts)
        {
            await ApplySegmentAsync(database, new[] { op }, from);
            from++;
        }
    }

    private static async Task DeliverMixedAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> create,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> mixed)
    {
        await ApplySegmentAsync(database, create, 1);
        var from = create.Count + 1;
        foreach (var op in mixed)
        {
            await ApplySegmentAsync(database, new[] { op }, from);
            from++;
        }
    }

    private static async Task<ReplicationV2ApplyResult> ApplySegmentAsync(
        TemporaryV11Database database,
        IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp> ops,
        long fromRelaySeq)
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(ops, fromRelaySeq: fromRelaySeq);
        var service = new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path);
        return await service.ApplySegmentAsync(
            new ReplicationV2ApplyRequest(
                PeerA,
                GenerationA,
                ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
                1,
                segment,
                DateTimeOffset.Parse("2026-08-11T13:00:00+08:00")));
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

    private static CreatedBatch BuildItemCreate(string itemId, int logicalVersion, int originSeqBase)
    {
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>();
        var entityOpId = OpId(logicalVersion * 100 + 1);
        ops.Add(ReplicationV2SegmentBuilder.SetOp(entityOpId, "items", itemId, "$entity", """{"state":"active"}""", logicalVersion: logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase));
        var fieldIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 2;
        foreach (var field in AllItemFields)
        {
            var opId = OpId(logicalVersion * 100 + index);
            fieldIds[field] = opId;
            ops.Add(ReplicationV2SegmentBuilder.SetOp(opId, "items", itemId, field, ItemFieldValue(field), logicalVersion: logicalVersion, batchId: BatchId(logicalVersion * 100), originSeq: originSeqBase + index));
            index++;
        }

        return new CreatedBatch(ops.ToArray(), fieldIds);
    }

    private sealed record CreatedBatch(ReplicationV2SegmentBuilder.BuildOp[] Ops, Dictionary<string, string> FieldOpIds);

    private static readonly string[] AllItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<Dictionary<string, string>> EffectiveRegistersAsync(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT field, op_id FROM replication_field_versions WHERE tbl='items' AND item_id='p-item' AND field IN ('owner','text')";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private static async Task<List<OpRow>> ReadOpsAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at FROM replication_ops";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<OpRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new OpRow(
                reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetInt64(9), reader.GetString(10), reader.GetString(11)));
        }

        return rows;
    }

    private sealed record OpRow(
        string OpId, string OriginDeviceId, long OriginSeq, string BatchId,
        string Tbl, string ItemId, string Field, string Kind, string ValueJson, long LogicalVersion,
        string BaseOpId, string CreatedAt);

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

    private sealed class FakeRemoteStore : IRemoteStore
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

        public bool IsWritable => false;

        public void SetText(string path, string content) => _files[path] = content;

        public Task<RemoteFile?> GetAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(_files.TryGetValue(path, out var content)
                ? new RemoteFile(path, System.Text.Encoding.UTF8.GetBytes(content), null)
                : null);

        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteEntry>>([]);

        public Task PutAsync(string path, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
