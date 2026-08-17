using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class LifecycleStatusWriteTests
{
    /// <summary>
    /// CR-099（契约 v2）：非终态只剩 OPEN / FOLLOW_UP 两个。退役写法 IN_PROGRESS / WAITING 传进来
    /// 不报错、归一到 FOLLOW_UP——但既然已经是 FOLLOW_UP，就不再产生新的 status 事件（同值早退）。
    /// </summary>
    [TestMethod]
    public async Task SetLifecycleStatusAsync_PersistsBothNonTerminalStatesAndNormalizesRetiredAliases()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "WORK_TASK",
            ItemType = "task",
            Text = "three-state lifecycle",
            OriginRef = "sj-three-state",
        });

        foreach (var (requested, canonical, legacy) in new[]
                 {
                     ("FOLLOW_UP", "FOLLOW_UP", "跟进中"),
                     ("IN_PROGRESS", "FOLLOW_UP", "跟进中"),
                     ("WAITING", "FOLLOW_UP", "跟进中"),
                     ("OPEN", "OPEN", "未处理"),
                 })
        {
            var changed = await writer.SetLifecycleStatusAsync(task.Id, requested);
            Assert.AreEqual(canonical, changed.CanonicalStatus);
            Assert.AreEqual(legacy, changed.Status);
            Assert.IsTrue(changed.UpdatedAtMillis > 0);
        }

        var statusEvents = (await database.GetOutboxAsync()).Where(row => row.Event == "status").ToArray();
        Assert.AreEqual(2, statusEvents.Length, "退役别名归一后与当前值相同，不应制造多余的 status 事件。");
        using var payload = JsonDocument.Parse(statusEvents[^1].Payload);
        Assert.AreEqual("OPEN", payload.RootElement.GetProperty("canonical_status").GetString());
        Assert.AreEqual("未处理", payload.RootElement.GetProperty("status").GetString());
        Assert.IsTrue(payload.RootElement.GetProperty("status_updated_at_ms").GetInt64() > 0);
    }

    [TestMethod]
    public async Task SetLifecycleStatusAsync_RejectsTerminalAndNonTodoTransitions_AndPatchCannotBypassClosure()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "lifecycle guard" });
        var fact = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "SITE_FACT",
            ItemType = "note",
            Text = "fact guard",
        });

        var terminal = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            writer.SetLifecycleStatusAsync(task.Id, "DONE"));
        StringAssert.Contains(terminal.Message, "CloseAsync");
        // CANCELLED 已归一到 DONE，所以它照样必须走 CloseAsync。
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            writer.SetLifecycleStatusAsync(task.Id, "CANCELLED"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            writer.SetLifecycleStatusAsync(fact.Id, "FOLLOW_UP"));

        var bypass = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["status"] = "已闭环",
                ["result"] = "must not bypass",
            })));
        StringAssert.Contains(bypass.Message, "CloseAsync");
    }

    [TestMethod]
    public async Task StatusEvent_IsCapabilityGatedAndAcknowledgedOnlyByMatchingCanonicalStatusAndVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "WORK_TASK",
            ItemType = "task",
            Text = "mobile lifecycle acknowledgement",
            OriginRef = "sj-status-ack",
        });
        var remote = new FakeRemoteStore();
        var sync = new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

        // A strict 1.0 peer must keep the event in the outbox rather than receiving an unknown
        // event it could silently ignore.
        remote.SetText("/工地记录/待办/上行.json", EmptyUplink("{}"));
        await sync.IngestAsync();
        await writer.SetLifecycleStatusAsync(task.Id, "FOLLOW_UP");
        var deferred = await sync.ExportAsync();
        Assert.IsTrue(deferred.Errors.Any(error => error.Contains("lifecycle", StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "status").Delivered);

        // Once the peer explicitly confirms the new event, the downlink carries epoch-ms source
        // version and only an equivalent reflected snapshot ACKs it.
        remote.SetText("/工地记录/待办/上行.json", EmptyUplink("{\"canonical_three_types\":true,\"canonical_three_statuses\":true,\"field_presence\":true,\"tombstones\":true}"));
        await sync.IngestAsync();
        var exported = await sync.ExportAsync();
        Assert.IsTrue(exported.DownlinkPutSucceeded);
        var downlink = await remote.GetAsync("/工地记录/待办/下行.json");
        Assert.IsNotNull(downlink);
        using (var document = JsonDocument.Parse(downlink!.Content))
        {
            var status = document.RootElement.GetProperty("events")
                .EnumerateArray()
                .Single(entry => entry.GetProperty("event").GetString() == "status");
            Assert.AreEqual("sj-status-ack", status.GetProperty("item_id").GetString());
            Assert.AreEqual("FOLLOW_UP", status.GetProperty("payload").GetProperty("canonical_status").GetString());
            Assert.IsTrue(status.GetProperty("payload").GetProperty("status_updated_at_ms").GetInt64() > 0);
        }

        var statusOutbox = (await database.GetOutboxAsync()).Single(row => row.Event == "status");
        using var payload = JsonDocument.Parse(statusOutbox.Payload);
        var version = payload.RootElement.GetProperty("status_updated_at_ms").GetInt64();
        remote.SetText(
            "/工地记录/待办/上行.json",
            $$"""
            {
              "schema_version":"1.0",
              "protocol_version":"1.1",
              "capabilities":{"canonical_three_types":true,"canonical_three_statuses":true,"field_presence":true,"tombstones":true},
              "generated_at":"2026-08-13T10:00:00+08:00",
              "items":[{"id":"sj-status-ack","item_type":"task","canonical_type":"WORK_TASK","text":"mobile lifecycle acknowledgement","status":"跟进中","canonical_status":"FOLLOW_UP","created_at":"2026-08-13T09:00:00+08:00","updated_at_ms":{{version}},"status_updated_at_ms":{{version}}}],
              "recent_closed":[]
            }
            """);

        var ingested = await sync.IngestAsync();
        Assert.IsTrue(ingested.Acknowledged >= 1);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "status").Delivered);
    }

    private static string EmptyUplink(string capabilities) =>
        $$"""
        {"schema_version":"1.0","protocol_version":"1.1","capabilities":{{capabilities}},"generated_at":"2026-08-13T09:00:00+08:00","items":[],"recent_closed":[]}
        """;

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
