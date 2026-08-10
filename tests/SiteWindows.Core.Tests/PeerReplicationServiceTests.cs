using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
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
    public async Task ParsePeerStateAsync_ReturnsSummaryWithoutWriting()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var peer = OpenPeer(database);
        var exported = await peer.ExportEndpointStateAsync("2026-08-09T10:00:00+08:00");
        var itemCountBefore = await database.GetCountAsync("items");

        var summary = await peer.ParsePeerStateAsync(exported);

        Assert.AreEqual("", summary.DeviceId);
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

    private static IPeerReplicationService OpenPeer(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenPeerReplicationService(database.Path);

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
            INSERT INTO timeline(id, item_id, at, by_end, action, content)
            VALUES(10, 'pc-task-a', '2026-08-08T08:00:00+08:00', 'pc', 'create', '任务创建')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('node-1', '1', '主体工程', '2026-08-08T08:00:00+08:00')
            """);

        return database;
    }
}
