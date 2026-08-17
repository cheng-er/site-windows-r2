using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class GoldenFixtureTests
{
    [TestMethod]
    public async Task IngestsFullCapabilityUplink_PreservesTypesStatusesPresenceAndTombstone()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/待办/上行.json", File.ReadAllText(ContractCatalog.GoldenPath("上行-全能力.json")));

        var result = await CreateSync(database, remote).IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.AreEqual(0, result.FailedItems, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Reason)));
        Assert.AreEqual(8, items.Count);
        // CR-099（契约 v2）：金标只含三类；sj-cap-reminder / sj-cap-fact 已改为三类内的等价条目。
        Assert.AreEqual("WORK_TASK", items["sj-cap-reminder"].CanonicalType);
        Assert.AreEqual("OPEN", items["sj-cap-reminder"].CanonicalStatus);
        Assert.AreEqual("", items["sj-cap-reminder"].DueAt);
        Assert.AreEqual("WORK_NOTE", items["sj-cap-fact"].CanonicalType);
        Assert.AreEqual("SITE_ISSUE", items["sj-cap-issue"].CanonicalType);
        Assert.AreEqual("FOLLOW_UP", items["sj-cap-issue"].CanonicalStatus);
        Assert.AreEqual("安全", items["sj-cap-issue"].Category);
        // sj-cap-presence 守的是 field_presence 边界：due_at 显式空串 vs sj-cap-reminder 整个键缺失。
        Assert.AreEqual("WORK_TASK", items["sj-cap-presence"].CanonicalType);
        Assert.AreEqual("FOLLOW_UP", items["sj-cap-presence"].CanonicalStatus);
        Assert.AreEqual("", items["sj-cap-presence"].DueAt);
        Assert.AreEqual("WORK_NOTE", items["sj-cap-note"].CanonicalType);
        Assert.AreEqual("FOLLOW_UP", items["sj-cap-follow"].CanonicalStatus);
        Assert.AreEqual("DONE", items["sj-cap-done"].CanonicalStatus);
        // CR-099：「终止」是闭环模式不是状态——终止过的条目落库同样是 DONE。
        Assert.AreEqual("DONE", items["sj-cap-terminated"].CanonicalStatus);
        Assert.AreEqual("测试终止A", items["sj-cap-terminated"].Result);
        Assert.IsFalse(items.ContainsKey("sj-cap-deleted"));
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_tombstones"));
    }

    /// <summary>
    /// CR-099（契约 v2）兼容读取：旧 APK 仍会带 <c>canonical_five_types</c> / <c>canonical_six_statuses</c> 旧位名，
    /// 以及 DAILY_REMINDER / SITE_FACT / IN_PROGRESS / WAITING / CANCELLED 这些退役值。
    /// 读入口必须全部归一到三类三状态，且不得失败、不得当成新值入库。
    /// </summary>
    [TestMethod]
    public async Task IngestsOldApkUplink_NormalizesRetiredTypesAndStatusesToThree()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/待办/上行.json", File.ReadAllText(ContractCatalog.GoldenPath("上行-旧APK残留-兼容.json")));

        var result = await CreateSync(database, remote).IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.AreEqual(0, result.FailedItems, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Reason)));
        Assert.AreEqual(5, items.Count);
        Assert.AreEqual("WORK_TASK", items["sj-cap-reminder"].CanonicalType, "DAILY_REMINDER 归一为待办。");
        Assert.AreEqual("task", items["sj-cap-reminder"].ItemType);
        Assert.AreEqual("WORK_NOTE", items["sj-cap-fact"].CanonicalType, "SITE_FACT 归一为记录。");
        Assert.AreEqual("note", items["sj-cap-fact"].ItemType);
        Assert.AreEqual("FOLLOW_UP", items["sj-cap-inprogress"].CanonicalStatus, "IN_PROGRESS 归一为跟进中。");
        Assert.AreEqual("跟进中", items["sj-cap-inprogress"].Status);
        Assert.AreEqual("FOLLOW_UP", items["sj-cap-waiting"].CanonicalStatus, "WAITING 归一为跟进中。");
        Assert.AreEqual("DONE", items["sj-cap-cancelled"].CanonicalStatus, "CANCELLED 归一为已闭环。");
        Assert.AreEqual("已闭环", items["sj-cap-cancelled"].Status);
        foreach (var item in items.Values)
        {
            Assert.IsTrue(item.CanonicalType is "SITE_ISSUE" or "WORK_TASK" or "WORK_NOTE",
                $"库里不得出现三类之外的值：{item.Id}={item.CanonicalType}");
            Assert.IsTrue(item.CanonicalStatus is "OPEN" or "FOLLOW_UP" or "DONE",
                $"库里不得出现三状态之外的值：{item.Id}={item.CanonicalStatus}");
        }
    }

    [TestMethod]
    public async Task IngestsLegacyPeerUplink_ProjectsThreeStatesAndKeepsEveryItem()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/待办/上行.json", File.ReadAllText(ContractCatalog.GoldenPath("上行-legacy对端.json")));

        var result = await CreateSync(database, remote).IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.AreEqual(0, result.FailedItems, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Reason)));
        Assert.AreEqual(4, items.Count);
        Assert.AreEqual("SITE_ISSUE", items["sj-leg-issue"].CanonicalType);
        Assert.AreEqual("OPEN", items["sj-leg-issue"].CanonicalStatus);
        Assert.AreEqual("issue", items["sj-leg-issue"].ItemType);
        Assert.AreEqual("WORK_TASK", items["sj-leg-task"].CanonicalType);
        Assert.AreEqual("FOLLOW_UP", items["sj-leg-task"].CanonicalStatus);
        Assert.AreEqual("跟进中", items["sj-leg-task"].Status);
        Assert.AreEqual("WORK_NOTE", items["sj-leg-note"].CanonicalType);
        Assert.AreEqual("note", items["sj-leg-note"].ItemType);
        Assert.AreEqual("DONE", items["sj-leg-closed"].CanonicalStatus);
        Assert.AreEqual("已闭环", items["sj-leg-closed"].Status);
    }

    [TestMethod]
    public async Task ExportedDownlink_CoversSevenEventsAndMatchesGoldenKeySets()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/待办/上行.json",
            """
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-13T09:00:00+08:00",
              "capabilities": {
                "canonical_three_types": true,
                "canonical_six_statuses": true,
                "field_presence": true,
                "tombstones": true
              },
              "items": [],
              "recent_closed": []
            }
            """);
        var sync = CreateSync(database, remote);
        Assert.AreEqual(0, (await sync.IngestAsync()).FailedItems);

        var writer = OpenWriter(database);
        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "测试问题A" });
        var linked = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "测试问题A",
            OriginRef = "sj-a2-linked",
        });
        await writer.PatchAsync(linked.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-14T10:00:00+08:00",
        }));
        await writer.PatchAsync(linked.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "2026-08-14T08:00:00+08:00",
        }));
        await writer.SetLifecycleStatusAsync(linked.Id, "FOLLOW_UP");
        var doomed = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "测试问题A",
            OriginRef = "sj-a2-delete",
        });
        await writer.DeleteAsync(doomed.Id);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "测试问题A" });
        await writer.PromoteAsync(note.Id, new PromotionDraft());
        await writer.CloseAsync(linked.Id, "测试闭环A", CloseMode.Normal);

        var export = await sync.ExportAsync();
        Assert.IsTrue(export.DownlinkPutSucceeded, string.Join(Environment.NewLine, export.Errors));
        var downlink = remote.Puts.Single(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal));
        using var produced = JsonDocument.Parse(Encoding.UTF8.GetString(downlink.Content));
        using var golden = JsonDocument.Parse(File.ReadAllText(ContractCatalog.GoldenPath("下行-全事件.json")));

        CollectionAssert.AreEquivalent(ObjectKeys(golden.RootElement), ObjectKeys(produced.RootElement));
        CollectionAssert.AreEquivalent(
            ObjectKeys(golden.RootElement.GetProperty("capabilities")),
            ObjectKeys(produced.RootElement.GetProperty("capabilities")));

        var producedEvents = produced.RootElement.GetProperty("events").EnumerateArray().ToArray();
        var goldenEvents = golden.RootElement.GetProperty("events").EnumerateArray().ToArray();
        var producedKinds = producedEvents.Select(value => value.GetProperty("event").GetString()).ToHashSet(StringComparer.Ordinal);
        var goldenKinds = goldenEvents.Select(value => value.GetProperty("event").GetString()).ToHashSet(StringComparer.Ordinal);
        CollectionAssert.AreEquivalent(goldenKinds.ToArray(), producedKinds.ToArray());
        Assert.AreEqual(7, goldenKinds.Count);

        foreach (var kind in goldenKinds)
        {
            var expectedKeys = ObjectKeys(goldenEvents.Single(value => value.GetProperty("event").GetString() == kind).GetProperty("payload"));
            foreach (var actual in producedEvents.Where(value => value.GetProperty("event").GetString() == kind))
            {
                CollectionAssert.AreEquivalent(ObjectKeys(actual), new[] { "event", "item_id", "payload" });
                CollectionAssert.AreEquivalent(expectedKeys, ObjectKeys(actual.GetProperty("payload")), kind);
            }
        }
    }

    private static string[] ObjectKeys(JsonElement value) =>
        value.EnumerateObject().Select(property => property.Name).ToArray();

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static ISyncService CreateSync(TemporaryV11Database database, FakeRemoteStore remote) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
