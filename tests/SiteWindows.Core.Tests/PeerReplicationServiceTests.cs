using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class PeerReplicationServiceTests
{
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
}
