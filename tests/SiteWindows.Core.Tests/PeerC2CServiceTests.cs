using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class PeerC2CServiceTests
{
    [TestMethod]
    public async Task Factory_OpensP1AndP2TransportsFromLocalConfig()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var configPath = Path.ChangeExtension(database.Path, ".json");
        var remoteDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "remote");
        Directory.CreateDirectory(remoteDirectory);
        await File.WriteAllTextAsync(configPath, $$"""
            {"site_record_dir":"{{remoteDirectory.Replace("\\", "\\\\")}}","data_dir":""}
            """);

        var factory = new SiteWindowsCoreFactory();
        Assert.IsNotNull(factory.OpenPeerEndpointTransport(configPath));
        Assert.IsNotNull(factory.OpenPeerC2CService(database.Path, configPath));
    }

    [TestMethod]
    public async Task SyncOnceAsync_UploadsPullsMergesAndPublishesMergedRevision()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var factory = new SiteWindowsCoreFactory();
        await factory.CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync("INSERT INTO meta(k, v) VALUES('device_id', 'pc-local') ON CONFLICT(k) DO UPDATE SET v=excluded.v");
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, status, sync_rev)
            VALUES('local-task', 'task', '本机任务', '2026-08-09T08:00:00+08:00',
                   '2026-08-09T08:00:00+08:00', '未处理', 1)
            """);
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/端点/pc-peer.json", """
            {"schema_version":"1.0","device_id":"pc-peer","generated_at":"2026-08-09T10:00:00+08:00",
             "items":[{"id":"peer-task","item_type":"task","text":"对端任务",
                       "created_at":"2026-08-09T09:00:00+08:00","updated_at":"2026-08-09T09:00:00+08:00",
                       "status":"未处理","sync_rev":1}],
             "timeline":[],"next_steps":[],"recurrences":[],"progress_nodes":[],"daily_logs":[],
             "tombstones":[],"sync_rev_watermark":7}
            """);
        var service = new SqlitePeerC2CService(
            new SqliteConnectionFactory(database.Path),
            remote,
            new SiteWindows.Core.Models.SyncOptions());

        var result = await service.SyncOnceAsync(
            "pc-local",
            relayPhoneChanges: false,
            DateTimeOffset.Parse("2026-08-09T11:00:00+08:00"));

        Assert.IsTrue(result.Succeeded, result.Error);
        Assert.AreEqual(1, result.Peers.Count);
        Assert.AreEqual(1, result.Peers[0].Merge.AppliedCount);
        Assert.AreEqual(2L, await database.GetCountAsync("items"));
        Assert.AreEqual("7", await database.GetMetaAsync("peer_cursor:pc-peer"));
        var uploaded = await remote.GetAsync("/工地记录/端点/pc-local.json");
        Assert.IsNotNull(uploaded);
        var uploadedJson = Encoding.UTF8.GetString(uploaded.Content);
        StringAssert.Contains(uploadedJson, "peer-task", "合并后的第二次发布必须带出新数据");
        Assert.IsTrue(result.PublishedRevision >= 3, $"published={result.PublishedRevision}");
    }

    [TestMethod]
    public async Task SyncOnceAsync_RepeatedUnchangedPeerFileIsCursorIdempotent()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync("INSERT INTO meta(k, v) VALUES('device_id', 'pc-local') ON CONFLICT(k) DO UPDATE SET v=excluded.v");
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/端点/pc-peer.json", """
            {"schema_version":"1.0","device_id":"pc-peer","generated_at":"2026-08-09T10:00:00+08:00",
             "items":[],"timeline":[],"next_steps":[],"recurrences":[],"progress_nodes":[],
             "daily_logs":[],"tombstones":[],"sync_rev_watermark":7}
            """);
        var service = new SqlitePeerC2CService(
            new SqliteConnectionFactory(database.Path), remote, new SiteWindows.Core.Models.SyncOptions());

        await service.SyncOnceAsync("pc-local", false, DateTimeOffset.Parse("2026-08-09T11:00:00+08:00"));
        var second = await service.SyncOnceAsync("pc-local", false, DateTimeOffset.Parse("2026-08-09T11:02:00+08:00"));

        Assert.IsTrue(second.Succeeded, second.Error);
        Assert.IsTrue(second.Peers[0].Merge.Skipped);
        Assert.AreEqual(0L, await database.GetCountAsync("edit_log"));
    }
}
