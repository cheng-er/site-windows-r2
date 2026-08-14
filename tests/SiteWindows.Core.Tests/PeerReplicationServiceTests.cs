using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class PeerReplicationServiceTests
{
    private const string GenerationV1 = "d0000000000000000000000000000004";
    [TestMethod]
    public async Task ExportEndpointStateAsync_IncludesCountsAndWatermark()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);

        var json = await peer.ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.AreEqual("1.0", root.GetProperty("schema_version").GetString());
        Assert.AreEqual("2026-08-09T10:00:00+08:00", root.GetProperty("generated_at").GetString());
        Assert.AreEqual(2, root.GetProperty("items").GetArrayLength());
        Assert.AreEqual(1, root.GetProperty("timeline").GetArrayLength());
        Assert.AreEqual(1, root.GetProperty("progress_nodes").GetArrayLength());
        Assert.AreEqual(1, root.GetProperty("sync_rev_watermark").GetInt32());
    }

    [TestMethod]
    public async Task ExportEndpointStateAsync_UsesCanonicalItemSurfaceAndLegacyPeerCanStillParseIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            UPDATE items
            SET canonical_type='SITE_FACT', canonical_status='OPEN', business_date='2026-08-09',
                created_at_ms=1786204800123, updated_at_ms=1786204860456,
                due_updated_at_ms=0, remind_updated_at_ms=0, closed_at_ms=0
            WHERE id='pc-task-a'
            """);
        var peer = OpenPeer(database);

        var exported = await peer.ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");
        using var document = JsonDocument.Parse(exported);
        var item = document.RootElement.GetProperty("items")
            .EnumerateArray().Single(row => row.GetProperty("id").GetString() == "pc-task-a");

        Assert.AreEqual("SITE_FACT", item.GetProperty("canonical_type").GetString());
        Assert.AreEqual("OPEN", item.GetProperty("canonical_status").GetString());
        Assert.AreEqual("2026-08-09", item.GetProperty("business_date").GetString());
        Assert.AreEqual(1786204800123L, item.GetProperty("created_at_ms").GetInt64());
        Assert.AreEqual(1786204860456L, item.GetProperty("updated_at_ms").GetInt64());

        // v1 endpoint parsing remains summary-only and must accept both the additive fields
        // above and an older peer item which omits every canonical/ms property.
        var summary = await peer.ParsePeerStateAsync(exported);
        Assert.AreEqual(2, summary.ItemCount);
        var legacySummary = await peer.ParsePeerStateAsync("""
            {"schema_version":"1.0","device_id":"pc-old","generated_at":"2026-08-09T10:00:00+08:00",
             "items":[{"id":"old","item_type":"task","text":"legacy","created_at":"2026-08-09T08:00:00+08:00","updated_at":"2026-08-09T08:00:00+08:00","status":"未处理","sync_rev":1}],
             "timeline":[],"next_steps":[],"recurrences":[],"progress_nodes":[],"daily_logs":[],"tombstones":[],"sync_rev_watermark":1}
            """);
        Assert.AreEqual(1, legacySummary.ItemCount);
    }

    [TestMethod]
    public async Task ExportEndpointStateAsync_DoesNotWriteDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);
        var itemCountBefore = await database.GetCountAsync("items");
        var editLogCountBefore = await database.GetCountAsync("edit_log");

        _ = await peer.ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");

        Assert.AreEqual(itemCountBefore, await database.GetCountAsync("items"));
        Assert.AreEqual(editLogCountBefore, await database.GetCountAsync("edit_log"));
    }

    [TestMethod]
    public async Task ExportEndpointStateAsync_IncludesDeviceIdentityAndProgressLockFields()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync("INSERT INTO meta(k, v) VALUES('device_id', 'pc-local') ON CONFLICT(k) DO UPDATE SET v=excluded.v");
        await database.ExecuteAsync(
            """
            UPDATE progress_nodes
            SET locked=1, locked_at='2026-08-09T09:00:00+08:00', locked_by='pc-local'
            WHERE id='node-1'
            """);

        var json = await OpenPeer(database)
            .ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.AreEqual("pc-local", root.GetProperty("device_id").GetString());
        var node = root.GetProperty("progress_nodes")[0];
        Assert.AreEqual(1, node.GetProperty("locked").GetInt32());
        Assert.AreEqual("2026-08-09T09:00:00+08:00", node.GetProperty("locked_at").GetString());
        Assert.AreEqual("pc-local", node.GetProperty("locked_by").GetString());
    }

    [TestMethod]
    public async Task ParsePeerStateAsync_ReturnsSummaryWithoutWriting()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);
        var exported = await peer.ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");
        var itemCountBefore = await database.GetCountAsync("items");

        var summary = await peer.ParsePeerStateAsync(exported);

        Assert.AreEqual(await database.GetMetaAsync("device_id"), summary.DeviceId);
        Assert.AreEqual("2026-08-09T10:00:00+08:00", summary.GeneratedAt);
        Assert.AreEqual(2, summary.ItemCount);
        Assert.AreEqual(1, summary.TimelineCount);
        Assert.AreEqual(0, summary.NextStepsCount);
        Assert.AreEqual(0, summary.RecurrenceCount);
        Assert.AreEqual(1, summary.ProgressNodeCount);
        Assert.AreEqual(0, summary.DailyLogCount);
        Assert.AreEqual(0, summary.TombstoneCount);
        Assert.AreEqual(itemCountBefore, await database.GetCountAsync("items"));
    }

    [TestMethod]
    public async Task ParsePeerStateAsync_HandlesMinimalPeerJson()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var peer = OpenPeer(database);

        var summary = await peer.ParsePeerStateAsync("""
            {"schema_version":"1.0","device_id":"pc-other","generated_at":"2026-08-09T10:00:00+08:00",
             "items":[],"timeline":[],"next_steps":[],"recurrences":[],"progress_nodes":[],
             "daily_logs":[],"tombstones":[],"sync_rev_watermark":0}
            """);

        Assert.AreEqual("pc-other", summary.DeviceId);
        Assert.AreEqual(0, summary.ItemCount);
    }

    [TestMethod]
    public async Task GetOrCreateDeviceIdAsync_CreatesStableIdOnFirstCall()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var device = new SiteWindowsCoreFactory().OpenPeerDeviceService(database.Path);

        var first = await device.GetOrCreateDeviceIdAsync();
        var second = await device.GetOrCreateDeviceIdAsync();

        Assert.IsTrue(first.StartsWith("pc-", StringComparison.Ordinal), first);
        Assert.AreEqual(11, first.Length);
        Assert.AreEqual(first, second);
        Assert.AreEqual(first, await database.GetMetaAsync("device_id"));
    }

    [TestMethod]
    public async Task ExchangeAsync_UploadsAndDownloadsPeerStates()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);
        var remote = new FakeRemoteStore();
        var transport = new PeerEndpointTransportWrapper(remote);

        var result = await transport.ExchangeAsync(peer, "pc-local");

        Assert.IsTrue(result.Succeeded, result.Error);
        Assert.AreEqual("/工地记录/端点/pc-local.json", result.UploadedPath);
        Assert.AreEqual(0, result.PeerSummaries.Count);

        // 模拟对端文件存在
        remote.SetText("/工地记录/端点/pc-other.json", """
            {"schema_version":"1.0","device_id":"pc-other","generated_at":"2026-08-09T11:00:00+08:00",
             "items":[{"id":"x","item_type":"task","text":"对端任务","created_at":"2026-08-09T10:00:00+08:00",
                       "updated_at":"2026-08-09T10:00:00+08:00","status":"未处理","sync_rev":1}],
             "timeline":[],"next_steps":[],"recurrences":[],"progress_nodes":[],"daily_logs":[],"tombstones":[],
             "sync_rev_watermark":1}
            """);

        result = await transport.ExchangeAsync(peer, "pc-local");
        Assert.AreEqual(1, result.PeerSummaries.Count);
        Assert.AreEqual("pc-other", result.PeerSummaries[0].DeviceId);
        Assert.AreEqual(1, result.PeerSummaries[0].ItemCount);
    }

    [TestMethod]
    public async Task ExchangeAsync_ReadOnlyRemote_ReturnsError()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);
        var remote = new FakeRemoteStore { IsWritable = false };
        var transport = new PeerEndpointTransportWrapper(remote);

        var result = await transport.ExchangeAsync(peer, "pc-local");

        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Error, "只读");
    }

    private static IPeerReplicationService OpenPeer(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenPeerReplicationService(database.Path);

    // ─────────────────────────── CR-034 阶段 E：v1 merge 的代际归属 ───────────────────────────

    [TestMethod]
    public async Task MergePeerStateAsync_CreatingNodeWithCurrentMarker_AssignsCurrentGenerationAndEmitsAnchorInCompleteCreateBatch()
    {
        // CR-034 6.3：v1 merge 在当前 generation 内创建新节点时归属当前 generation，
        // 并在完整 create batch 中提供 generation 锚；v1 JSON 自身不含 plan_generation_id。
        await using var database = await CreateMigratedDatabaseAsync();
        await EstablishCurrentGenerationAsync(database);
        var peerNode = new ProgressNode
        {
            Id = "nv-gen",
            Sequence = "7",
            Title = "对端新节点",
            Status = "未开始",
            UpdatedAt = "2026-08-09T12:00:00+08:00",
        };

        var result = await new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path)
            .MergePeerStateAsync(PeerState(5, progressNodes: [peerNode]), At("2026-08-09T13:00:00+08:00"));

        Assert.IsFalse(result.Skipped);
        Assert.AreEqual(1, result.AddedCount);
        Assert.AreEqual(GenerationV1, await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='nv-gen'"), "v1 创建物理行归属当前代。");
        var ops = await ReadNodeOpsAsync(database, "nv-gen");
        Assert.AreEqual(22, ops.Count, "完整 create batch = $entity + 20 字段 + 锚。");
        Assert.AreEqual(1, ops.Count(op => op.Field == "plan_generation_id"), "恰一个 generation 锚。");
        var anchor = ops.Single(op => op.Field == "plan_generation_id");
        Assert.AreEqual($"\"{GenerationV1}\"", anchor.ValueJson, "锚值等于当前 generation。");
        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count(), "共用一个 batch_id。");
        Assert.AreEqual(anchor.OpId, await ScalarTextAsync(
            database,
            "SELECT op_id FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='nv-gen' AND field='plan_generation_id'"),
            "锚 FV 指向锚 op。");
    }

    [TestMethod]
    public async Task MergePeerStateAsync_CreatingNodeWithoutCurrentMarker_RemainsLegacyEmptyGeneration()
    {
        // CR-034 6.3：无 marker 时 v1 merge 创建维持 legacy（物理 generation 空、不发 generation op）。
        await using var database = await CreateMigratedDatabaseAsync();
        var peerNode = new ProgressNode
        {
            Id = "nv-legacy",
            Sequence = "8",
            Title = "遗留对端节点",
            UpdatedAt = "2026-08-09T12:00:00+08:00",
        };

        await new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path)
            .MergePeerStateAsync(PeerState(5, progressNodes: [peerNode]), At("2026-08-09T13:00:00+08:00"));

        Assert.AreEqual("", await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='nv-legacy'"), "legacy 物理 generation 为空。");
        Assert.AreEqual(0L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE item_id='nv-legacy' AND field='plan_generation_id'"), "legacy 不发 generation op。");
        var ops = await ReadNodeOpsAsync(database, "nv-legacy");
        Assert.AreEqual(21, ops.Count, "legacy create batch = $entity + 20 字段。");
        Assert.IsFalse(ops.Any(op => op.Field == "plan_generation_id"), "legacy 无锚。");
    }

    [TestMethod]
    public async Task MergePeerStateAsync_UpdatingExistingNode_PreservesLocalPhysicalGenerationWithoutRemoteOverride()
    {
        // CR-034 6.3：v1 merge 更新现有节点保留本地物理 generation，不接受远端覆盖
        // （v1 JSON 无 plan_generation_id；update 路径不重发锚，普通字段经 base 链继承代际）。
        await using var database = await CreateMigratedDatabaseAsync();
        await EstablishCurrentGenerationAsync(database);
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        var localNode = new ProgressNode
        {
            Id = "nv-upd",
            Sequence = "1",
            Title = "本机节点",
            UpdatedAt = "2026-08-09T08:00:00+08:00",
        };
        var created = await merge.MergePeerStateAsync(
            PeerState(5, progressNodes: [localNode]), At("2026-08-09T09:00:00+08:00"));
        Assert.AreEqual(1, created.AddedCount, "本地节点经真实 v1 merge 创建（带代际锚）。");
        Assert.AreEqual(GenerationV1, await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='nv-upd'"), "创建即归属当前代。");

        var newerPeer = new ProgressNode
        {
            Id = "nv-upd",
            Sequence = "1",
            Title = "对端较新标题",
            Status = "进行中",
            UpdatedAt = "2026-08-09T14:00:00+08:00",
        };
        var result = await merge.MergePeerStateAsync(
            PeerState(6, progressNodes: [newerPeer]), At("2026-08-09T15:00:00+08:00"));

        Assert.AreEqual(1, result.UpdatedCount);
        Assert.AreEqual("对端较新标题", await ScalarTextAsync(database, "SELECT title FROM progress_nodes WHERE id='nv-upd'"), "业务字段更新生效。");
        Assert.AreEqual(GenerationV1, await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='nv-upd'"), "物理 generation 保持本地值。");
        Assert.AreEqual(1L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE item_id='nv-upd' AND field='plan_generation_id'"), "update 不重发 generation 锚（仍是 create 的 1 条）。");
        var updateOps = (await ReadNodeOpsAsync(database, "nv-upd"))
            .Where(op => op.Field == "title" && JsonDocument.Parse(op.ValueJson).RootElement.GetString() == "对端较新标题")
            .ToArray();
        Assert.AreEqual(1, updateOps.Length, "恰一个 title update op。");
        Assert.AreEqual(GenerationV1, await ResolveGenerationAsync(database, updateOps[0].OpId), "update op 经 base 链归属当前代。");
    }


    private sealed class PeerEndpointTransportWrapper : IPeerEndpointTransport
    {
        private readonly PeerEndpointTransport _inner;

        public PeerEndpointTransportWrapper(IRemoteStore remoteStore)
        {
            _inner = new PeerEndpointTransport(remoteStore, new SyncOptions());
        }

        public Task<PeerExchangeResult> ExchangeAsync(
            IPeerReplicationService peerService,
            string deviceId,
            CancellationToken ct = default)
            => _inner.ExchangeAsync(peerService, deviceId, ct);
    }

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, sync_rev)
            VALUES('pc-task-a', 'task', '任务A', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', '未处理', 1)
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, sync_rev)
            VALUES('pc-task-b', 'task', '任务B', '2026-08-08T09:00:00+08:00', '2026-08-08T09:00:00+08:00', '未处理', 0)
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO timeline(id, item_id, at, by_end, action, content, event_id)
            VALUES(10, 'pc-task-a', '2026-08-08T08:00:00+08:00', 'pc', 'create', '任务创建', 'legacy:pc-fixture:10')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('node-1', '1', '主体工程', '2026-08-08T08:00:00+08:00')
            """);

        return database;
    }

    // ─────────────────────────── CR-034 阶段 E helpers ───────────────────────────

    /// <summary>CR-034 E：用真实 v2 merge 应用空 node set marker batch，建立 current generation。</summary>
    private static async Task EstablishCurrentGenerationAsync(TemporaryV11Database database)
    {
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(GenerationV1, []);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(ops);
        await new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path)
            .ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment));
    }

    private static string PeerState(
        int watermark,
        IReadOnlyList<ProgressNode>? progressNodes = null) =>
        JsonSerializer.Serialize(new PeerEndpointState
        {
            DeviceId = "pc-peer",
            GeneratedAt = "2026-08-09T10:00:00+08:00",
            SyncRevWatermark = watermark,
            Items = [],
            Timeline = [],
            Recurrences = [],
            ProgressNodes = progressNodes ?? [],
            DailyLogs = [],
            Tombstones = [],
        });

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value);

    private static async Task<string> ScalarTextAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<long> ScalarLongAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed record OpRow(string OpId, string Field, string Kind, string ValueJson, string BatchId);

    private static async Task<IReadOnlyList<OpRow>> ReadNodeOpsAsync(TemporaryV11Database database, string itemId)
    {
        var rows = new List<OpRow>();
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, field, kind, value_json, batch_id
            FROM replication_ops WHERE item_id=$itemId ORDER BY relay_seq
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new OpRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return rows;
    }

    /// <summary>CR-034 E：用产品 D-1 resolver 解析已落盘 op 的代际。</summary>
    private static async Task<string?> ResolveGenerationAsync(TemporaryV11Database database, string opId)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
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
