using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text;
using System.Text.Json;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class B2SyncTests
{
    [TestMethod]
    public async Task Uplink_FirstSighting_RecordsButDoesNotApply()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-first";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        SetPhoneStatus(remote, phoneId, "OPEN");

        await CreateSync(database, remote).IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var logs = await database.GetEditLogsAsync();
        var timeline = await OpenQueries(database).GetTimelineAsync(item.Id);
        Assert.AreEqual("跟进中", state.Status);
        Assert.AreEqual("OPEN", state.SjLastStatus);
        Assert.IsFalse(logs.Any(log => log.ItemId == item.Id && log.Field == "status"));
        Assert.IsFalse(timeline.Any(entry => entry.Action == "status"));
    }

    [TestMethod]
    public async Task Uplink_RepeatedSameStatus_DoesNotOverwritePcEdit()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-repeat";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetPhoneStatus(remote, phoneId, "FOLLOW_UP");
        await sync.IngestAsync();
        await OpenWriter(database).PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "未处理",
        }));
        var statusAuditCountBeforeRepeat = (await database.GetEditLogsAsync())
            .Count(log => log.ItemId == item.Id && log.Field == "status");

        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var statusAuditCountAfterRepeat = (await database.GetEditLogsAsync())
            .Count(log => log.ItemId == item.Id && log.Field == "status");
        Assert.AreEqual("未处理", state.Status);
        Assert.AreEqual("FOLLOW_UP", state.SjLastStatus);
        Assert.AreEqual(statusAuditCountBeforeRepeat, statusAuditCountAfterRepeat);
    }

    [TestMethod]
    public async Task Uplink_LegacyStatusEdgeAfterFirstObservationAppliesWithoutInventingAStatusVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-edge";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetPhoneStatus(remote, phoneId, "FOLLOW_UP");
        await sync.IngestAsync();
        var baseline = await ReadItemSyncStateAsync(database, item.Id);
        var statusOpsBeforeLegacyChange = Convert.ToInt32(await ScalarTextAsync(
            database.Path,
            "SELECT COUNT(*) FROM replication_ops WHERE tbl='items' AND item_id='" + item.Id + "' AND field IN ('status','canonical_status')"));
        SetPhoneStatus(remote, phoneId, "OPEN");

        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var logs = await database.GetEditLogsAsync();
        Assert.AreEqual("未处理", state.Status,
            "首报只建立基线；后续旧端可见状态边沿仍必须同步。");
        Assert.AreEqual("OPEN", state.CanonicalStatus);
        Assert.AreEqual("OPEN", state.SjLastStatus);
        Assert.AreEqual(baseline.StatusUpdatedAtMillis, state.StatusUpdatedAtMillis,
            "Legacy edge must not invent an independent status source version.");
        Assert.IsTrue(logs.Any(log => log.Source == "win-ingest" && log.ItemId == item.Id && log.Field == "status"));
        Assert.IsTrue(
            Convert.ToInt32(await ScalarTextAsync(database.Path,
                "SELECT COUNT(*) FROM replication_ops WHERE tbl='items' AND item_id='" + item.Id + "' AND field IN ('status','canonical_status')"))
            > statusOpsBeforeLegacyChange);

        var syncRevAfterEdge = state.SyncRev;
        await sync.IngestAsync();
        var replay = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual(syncRevAfterEdge, replay.SyncRev);
        Assert.AreEqual("OPEN", replay.SjLastStatus);
    }

    [TestMethod]
    public async Task Uplink_NoChange_DoesNotBumpUpdatedAtOrSyncRev()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-noop";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetPhoneStatus(remote, phoneId, "FOLLOW_UP");
        await sync.IngestAsync();
        var seeded = await ReadItemSyncStateAsync(database, item.Id);

        await sync.IngestAsync();

        var repeated = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("FOLLOW_UP", repeated.SjLastStatus);
        Assert.AreEqual(seeded.UpdatedAt, repeated.UpdatedAt);
        Assert.AreEqual(seeded.SyncRev, repeated.SyncRev);
    }

    [TestMethod]
    public async Task Uplink_CloseStillWorksBothWays()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-close";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        SetPhoneStatus(remote, phoneId, "DONE");

        await CreateSync(database, remote).IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("已闭环", state.Status);
        Assert.AreEqual("手机端已闭环（未填写说明）", state.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(state.ClosedAt));
        Assert.AreEqual("sj", state.ClosedBy);
    }

    [TestMethod]
    public async Task Uplink_NewItem_RecordsInitialStatus()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-new";
        var remote = new FakeRemoteStore();
        SetPhoneStatus(remote, phoneId, "FOLLOW_UP");

        var result = await CreateSync(database, remote).IngestAsync();

        var state = await ReadItemSyncStateAsync(database, phoneId);
        Assert.AreEqual(1, result.Inserted);
        Assert.AreEqual("跟进中", state.Status);
        Assert.AreEqual("FOLLOW_UP", state.SjLastStatus);
    }

    [TestMethod]
    public async Task DailyIngest_KeepsOriginalStatusBehavior()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        const string dailyPath = "/工地记录/2026-08-10/2026-08-10.md";
        remote.SetText(
            dailyPath,
            "## 现场记录\n### 工作事项（跟进中）\n日报状态边沿测试\n");
        var sync = CreateSync(database, remote);
        await sync.IngestAsync();
        var item = (await OpenQueries(database).GetAllAsync()).Single();
        var initial = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("跟进中", initial.Status);
        Assert.AreEqual("", initial.SjLastStatus);
        remote.SetText(
            dailyPath,
            "## 现场记录\n### 工作事项\n日报状态边沿测试\n");

        await sync.IngestAsync();

        var updated = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("跟进中", updated.Status,
            "日报旧 grammar 没有独立 status 版本，不能用解析端当前时间回退 lifecycle。");
        Assert.AreEqual("", updated.SjLastStatus);
    }

    [TestMethod]
    public async Task Uplink_WorkNoteKeepsItsCanonicalTypeAndLifecycleWithoutLegacyStatusProjection()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-note";
        var remote = new FakeRemoteStore();
        SetUplink(
            remote,
            $$"""
            [{"id":"{{phoneId}}","item_type":"WORK_NOTE","text":"CR011 随手记","status":"FOLLOW_UP"}]
            """);

        var result = await CreateSync(database, remote).IngestAsync();

        var state = await ReadItemSyncStateAsync(database, phoneId);
        var item = (await OpenQueries(database).GetAllAsync()).Single(value => value.Id == phoneId);
        Assert.AreEqual(0, result.FailedItems);
        Assert.AreEqual("", state.Status);
        Assert.AreEqual("WORK_NOTE", item.CanonicalType);
        Assert.AreEqual("FOLLOW_UP", state.CanonicalStatus);
        Assert.AreEqual("FOLLOW_UP", state.SjLastStatus);
    }

    [TestMethod]
    public async Task IngestAsync_RepeatingTheSameUplinkSnapshot_IsIdempotentAndKeepsSiteFact()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/待办/上行.json",
            """
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-08T10:00:00+08:00",
              "items": [
                {
                  "id": "sj-fact-1",
                  "item_type": "SITE_FACT",
                  "text": "现场事实应进入事项池",
                  "photos": [],
                  "status": "OPEN",
                  "created_at": "2026-08-08T09:00:00+08:00"
                }
              ],
              "recent_closed": []
            }
            """);
        var sync = new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(
            database.Path,
            remote,
            new SyncOptions());

        var first = await sync.IngestAsync();
        var second = await sync.IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, first.Inserted);
        Assert.AreEqual(0, first.FailedItems);
        Assert.AreEqual(0, second.Inserted);
        Assert.AreEqual(0, second.Updated);
        Assert.AreEqual(0, second.AutoClosed);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("note", items[0].ItemType);
        Assert.AreEqual("现场事实应进入事项池", items[0].Text);
    }

    [TestMethod]
    public async Task IngestAsync_UsesPresenceAndMillisVersionsForDueClearAndUpdate()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(remote, """
            [
              {"id":"sj-empty","item_type":"WORK_TASK","text":"空值","status":"OPEN","due_at":"2026-08-10 09:00","due_updated_at":"2026-08-08 09:00"},
              {"id":"sj-same","item_type":"WORK_TASK","text":"同值","status":"OPEN","due_at":"2026-08-10 09:00","due_updated_at":"2026-08-08 09:00"},
              {"id":"sj-missing","item_type":"WORK_TASK","text":"缺戳","status":"OPEN","due_at":"2026-08-10 09:00","due_updated_at":"2026-08-08 09:00"},
              {"id":"sj-stamped","item_type":"WORK_TASK","text":"带戳","status":"OPEN","due_at":"2026-08-10 09:00","due_updated_at":"2026-08-08 09:00"}
            ]
            """);
        await sync.IngestAsync();

        SetUplink(remote, """
            [
              {"id":"sj-empty","item_type":"WORK_TASK","text":"空值","status":"OPEN","due_at":""},
              {"id":"sj-same","item_type":"WORK_TASK","text":"同值","status":"OPEN","due_at":"2026-08-10 09:00","due_updated_at":"2026-08-12 09:00"},
              {"id":"sj-missing","item_type":"WORK_TASK","text":"缺戳","status":"OPEN","due_at":"2026-08-11 09:00"},
              {"id":"sj-stamped","item_type":"WORK_TASK","text":"带戳","status":"OPEN","due_at":"2026-08-12 09:00","due_updated_at":"2026-08-12 09:00"}
            ]
            """, generatedAt: "2026-08-11T12:00:00+08:00");

        var result = await sync.IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id);

        Assert.AreEqual(4, result.Updated);
        Assert.AreEqual("", items["sj-empty"].DueAt, "An explicit empty due_at clears the field.");
        Assert.AreEqual("2026-08-11T12:00:00.000+08:00", items["sj-empty"].DueUpdatedAt);
        Assert.AreEqual(1786420800000L, items["sj-empty"].DueUpdatedAtMillis);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", items["sj-same"].DueAt);
        Assert.AreEqual("2026-08-12T09:00:00.000+08:00", items["sj-same"].DueUpdatedAt,
            "A newer version is retained even when the value text is identical.");
        Assert.AreEqual(1786496400000L, items["sj-same"].DueUpdatedAtMillis);
        Assert.AreEqual("2026-08-11T09:00:00+08:00", items["sj-missing"].DueAt);
        Assert.AreEqual("2026-08-11T12:00:00.000+08:00", items["sj-missing"].DueUpdatedAt);
        Assert.AreEqual(1786420800000L, items["sj-missing"].DueUpdatedAtMillis);
        Assert.AreEqual("2026-08-12T09:00:00+08:00", items["sj-stamped"].DueAt);
        Assert.AreEqual("2026-08-12T09:00:00.000+08:00", items["sj-stamped"].DueUpdatedAt);
        Assert.AreEqual(1786496400000L, items["sj-stamped"].DueUpdatedAtMillis);
    }

    [TestMethod]
    public async Task IngestAsync_UsesGeneratedAtMillisWhenRemindVersionIsAbsent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(remote, """
            [{"id":"sj-remind","item_type":"WORK_TASK","text":"提醒仲裁","status":"OPEN","remind_at":"2026-08-10 08:00","remind_updated_at":"2026-08-08 08:00"}]
            """);
        await sync.IngestAsync();
        SetUplink(
            remote,
            """
            [{"id":"sj-remind","item_type":"WORK_TASK","text":"提醒仲裁","status":"OPEN","remind_at":"2026-08-11 08:00"}]
            """,
            generatedAt: "2026-08-11T10:00:00+08:00");

        await sync.IngestAsync();
        var item = (await OpenQueries(database).GetAllAsync()).Single();

        Assert.AreEqual("2026-08-11T08:00:00+08:00", item.RemindAt);
        Assert.AreEqual("2026-08-11T10:00:00.000+08:00", item.RemindUpdatedAt);
        Assert.AreEqual(1786413600000L, item.RemindUpdatedAtMillis);
    }

    [TestMethod]
    public async Task IngestAsync_UsesMillisForTimeAcknowledgementAndAllowsAChangedEqualVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-ms-time-ack";
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "PC time clear",
            OriginRef = phoneId,
            DueAt = "2026-08-10T09:00:00+08:00",
        });
        await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "",
        }));
        var dueOutbox = (await database.GetOutboxAsync()).Single(row => row.Event == "due");
        using var duePayload = JsonDocument.Parse(dueOutbox.Payload);
        var dueVersion = duePayload.RootElement.GetProperty("due_updated_at_ms").GetInt64();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        // A matching empty value with an older version is not an ACK: otherwise a stale phone
        // snapshot could silently discard the PC's explicit clear.
        SetUplink(remote, $$"""
            [{"id":"{{phoneId}}","item_type":"WORK_TASK","text":"PC time clear",
              "canonical_status":"OPEN","due_at":"","due_updated_at_ms":{{dueVersion - 1}}}]
            """);
        var stale = await sync.IngestAsync();
        Assert.AreEqual(0, stale.Acknowledged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "due").Delivered);

        // The exact version is the durable acknowledgement of the clear.
        SetUplink(remote, $$"""
            [{"id":"{{phoneId}}","item_type":"WORK_TASK","text":"PC time clear",
              "canonical_status":"OPEN","due_at":null,"due_at_ms":null,"due_updated_at_ms":{{dueVersion}}}]
            """);
        var acknowledged = await sync.IngestAsync();
        Assert.AreEqual(1, acknowledged.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "due").Delivered);

        // A same-ms conflict is deferred and reported rather than arbitrarily overwritten.
        const long sameMillis = 1786496400123L;
        SetUplink(remote, $$"""
            [{"id":"sj-same-ms","item_type":"WORK_TASK","text":"same-ms",
              "canonical_status":"OPEN","due_at":"2026-08-12T09:00:00+08:00",
              "due_updated_at":"2026-08-12T12:00:00+08:00","due_updated_at_ms":{{sameMillis}}}]
            """);
        await sync.IngestAsync();
        SetUplink(remote, $$"""
            [{"id":"sj-same-ms","item_type":"WORK_TASK","text":"same-ms",
              "canonical_status":"OPEN","due_at":"2026-08-12T10:00:00+08:00",
              "due_updated_at":"2026-08-12T12:00:00+08:00","due_updated_at_ms":{{sameMillis}}}]
            """);
        var conflict = await sync.IngestAsync();

        var sameMillisItem = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == "sj-same-ms");
        Assert.AreEqual("2026-08-12T09:00:00+08:00", sameMillisItem.DueAt);
        Assert.AreEqual(1, conflict.FailedItems);
        Assert.IsTrue(conflict.Failures.Any(failure => failure.Reason.Contains("同毫秒版本", StringComparison.Ordinal)));

        // Two changes whose legacy stamps format to the same minute converge through different
        // millisecond versions.
        SetUplink(remote, $$"""
            [{"id":"sj-same-ms","item_type":"WORK_TASK","text":"same-ms",
              "canonical_status":"OPEN","due_at":"2026-08-12T10:00:00+08:00",
              "due_updated_at":"2026-08-12T12:00:00+08:00","due_updated_at_ms":{{sameMillis + 1}}}]
            """);
        await sync.IngestAsync();
        sameMillisItem = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == "sj-same-ms");
        Assert.AreEqual("2026-08-12T10:00:00+08:00", sameMillisItem.DueAt);
        Assert.AreEqual(sameMillis + 1, sameMillisItem.DueUpdatedAtMillis);
    }

    [TestMethod]
    public async Task IngestAsync_CloseAckRequiresTheMatchingCancelledLifecycle()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cancel-ack";
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "terminate on PC",
            OriginRef = phoneId,
        });
        var cancelled = await OpenWriter(database).CloseAsync(task.Id, "取消原因", CloseMode.Terminate);
        var closeOutbox = (await database.GetOutboxAsync()).Single(row => row.Event == "close");
        using var closePayload = JsonDocument.Parse(closeOutbox.Payload);
        var closedAtMillis = closePayload.RootElement.GetProperty("closed_at_ms").GetInt64();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","closed_at_ms":{{closedAtMillis}},"result":"取消原因","canonical_status":"DONE"}]""");
        var wrongTerminal = await sync.IngestAsync();
        Assert.AreEqual(0, wrongTerminal.Acknowledged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "close").Delivered);

        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","closed_at_ms":{{closedAtMillis}},"result":"取消原因","canonical_status":"CANCELLED"}]""");
        var matchingTerminal = await sync.IngestAsync();
        Assert.AreEqual(1, matchingTerminal.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "close").Delivered);
        Assert.AreEqual("CANCELLED", cancelled.CanonicalStatus);
    }

    [TestMethod]
    public async Task IngestAsync_RecentCloseUsesIndependentStatusVersionAndOnlySameTerminalPayloadIsIdempotent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-close-status-lww";
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "independent close version",
            OriginRef = phoneId,
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        var version = task.StatusUpdatedAtMillis + 100;

        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","canonical_status":"DONE","result":"first result","closed_at":"2026-08-13T10:00:00+08:00","closed_at_ms":1786586400000,"status_updated_at_ms":{{version}}}]""",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        var first = await sync.IngestAsync();
        Assert.AreEqual(0, first.FailedItems);
        var applied = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id);
        Assert.AreEqual("DONE", applied.CanonicalStatus);
        Assert.AreEqual(version, applied.StatusUpdatedAtMillis);

        // Identical terminal values at the same independent version are replay-safe.
        var replay = await sync.IngestAsync();
        Assert.AreEqual(0, replay.FailedItems);

        // A same-ms terminal result change must be diagnosed rather than silently dropped.
        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","canonical_status":"DONE","result":"conflicting result","closed_at":"2026-08-13T10:00:00+08:00","closed_at_ms":1786586400000,"status_updated_at_ms":{{version}}}]""",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        var sameVersionConflict = await sync.IngestAsync();
        Assert.AreEqual(1, sameVersionConflict.FailedItems);
        Assert.AreEqual("first result", (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id).Result);

        // A later independent lifecycle version is allowed to supersede a terminal value.
        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","canonical_status":"CANCELLED","result":"later cancellation","closed_at":"2026-08-13T10:01:00+08:00","closed_at_ms":1786586460000,"status_updated_at_ms":{{version + 1}}}]""",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        var later = await sync.IngestAsync();
        Assert.AreEqual(0, later.FailedItems);
        var superseded = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id);
        Assert.AreEqual("CANCELLED", superseded.CanonicalStatus);
        Assert.AreEqual("later cancellation", superseded.Result);
        Assert.AreEqual(version + 1, superseded.StatusUpdatedAtMillis);

        SetUplink(
            remote,
            "[]",
            $$"""[{"id":"{{phoneId}}","canonical_status":"DONE","result":"stale","closed_at":"2026-08-13T10:02:00+08:00","closed_at_ms":1786586520000,"status_updated_at_ms":{{version - 1}}}]""",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        var stale = await sync.IngestAsync();
        Assert.AreEqual(1, stale.FailedItems);
        Assert.AreEqual("CANCELLED", (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id).CanonicalStatus);
    }

    [TestMethod]
    public async Task IngestAsync_TerminalSnapshotUsesStatusVersionRatherThanClosedAtForLww()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-terminal-snapshot-lww";
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "terminal snapshot version",
            OriginRef = phoneId,
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string caps = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        var version = task.StatusUpdatedAtMillis + 100;

        SetUplink(remote, $$"""[{"id":"{{phoneId}}","item_type":"task","canonical_type":"WORK_TASK","text":"terminal snapshot version","canonical_status":"DONE","result":"snapshot done","closed_at":"2026-08-13T10:00:00+08:00","closed_at_ms":1786586400000,"status_updated_at_ms":{{version}}}]""", capabilities: caps);
        var first = await sync.IngestAsync();
        Assert.AreEqual(0, first.FailedItems);
        var applied = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id);
        Assert.AreEqual(version, applied.StatusUpdatedAtMillis,
            "Terminal snapshots must retain their independent lifecycle version, not closed_at_ms.");

        SetUplink(remote, $$"""[{"id":"{{phoneId}}","item_type":"task","canonical_type":"WORK_TASK","text":"terminal snapshot version","canonical_status":"CANCELLED","result":"snapshot cancel","closed_at":"2026-08-13T10:01:00+08:00","closed_at_ms":1786586460000,"status_updated_at_ms":{{version + 1}}}]""", capabilities: caps);
        var later = await sync.IngestAsync();
        Assert.AreEqual(0, later.FailedItems);
        Assert.AreEqual("CANCELLED", (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id).CanonicalStatus);

        SetUplink(remote, $$"""[{"id":"{{phoneId}}","item_type":"task","canonical_type":"WORK_TASK","text":"terminal snapshot version","canonical_status":"DONE","result":"stale done","closed_at":"2026-08-13T10:02:00+08:00","closed_at_ms":1786586520000,"status_updated_at_ms":{{version}}}]""", capabilities: caps);
        var stale = await sync.IngestAsync();
        Assert.AreEqual(1, stale.FailedItems);
        Assert.AreEqual("CANCELLED", (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id).CanonicalStatus);
    }

    [TestMethod]
    public async Task IngestAsync_RepeatedIdenticalFailureIsCountedEachCycleButLoggedOnce()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr091-deferred-dup";
        const string text = "CR091 deferred terminal conflict";
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = text,
            OriginRef = phoneId,
        });
        var closed = await writer.CloseAsync(task.Id, "pc closed result", CloseMode.Normal);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string conflictItems = """
            [{"id":"sj-cr091-deferred-dup","item_type":"task","canonical_type":"WORK_TASK","text":"CR091 deferred terminal conflict","canonical_status":"DONE","result":"stale phone result","closed_at":"2026-08-13T10:00:00+08:00","closed_at_ms":1786586400000}]
            """;
        const string sixCaps = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";

        SetUplink(remote, conflictItems);
        var first = await sync.IngestAsync();
        var failedAfterFirst = (await database.GetEditLogsAsync())
            .Count(log => log.Result == "failed" && log.ItemId == phoneId);
        Assert.AreEqual(1, first.FailedItems);
        Assert.IsTrue(first.Failures.Any(failure => failure.Reason.Contains("旧终态快照与已有终态冲突", StringComparison.Ordinal)));
        Assert.AreEqual(1, failedAfterFirst);

        var second = await sync.IngestAsync();
        var third = await sync.IngestAsync();
        var failedAfterRepeat = (await database.GetEditLogsAsync())
            .Count(log => log.Result == "failed" && log.ItemId == phoneId);
        Assert.AreEqual(1, second.FailedItems);
        Assert.AreEqual(1, third.FailedItems);
        Assert.AreEqual(1, failedAfterRepeat);

        SetUplink(remote, conflictItems, capabilities: sixCaps);
        var reasonChanged = await sync.IngestAsync();
        var failedAfterReasonChange = (await database.GetEditLogsAsync())
            .Count(log => log.Result == "failed" && log.ItemId == phoneId);
        Assert.AreEqual(1, reasonChanged.FailedItems);
        Assert.IsTrue(reasonChanged.Failures.Any(failure =>
            failure.Reason.Contains("canonical_six_statuses 快照的终态必须携带 status_updated_at_ms", StringComparison.Ordinal)));
        Assert.AreEqual(2, failedAfterReasonChange);

        SetUplink(
            remote,
            $$"""[{"id":"{{phoneId}}","item_type":"task","canonical_type":"WORK_TASK","text":"{{text}}","canonical_status":"{{closed.CanonicalStatus}}","result":{{JsonSerializer.Serialize(closed.Result)}},"closed_at":{{JsonSerializer.Serialize(closed.ClosedAt)}},"closed_at_ms":{{closed.ClosedAtMillis}}}]""");
        var matched = await sync.IngestAsync();
        Assert.AreEqual(0, matched.FailedItems);

        SetUplink(remote, conflictItems);
        var afterClear = await sync.IngestAsync();
        var failedAfterClear = (await database.GetEditLogsAsync())
            .Count(log => log.Result == "failed" && log.ItemId == phoneId);
        Assert.AreEqual(1, afterClear.FailedItems);
        Assert.AreEqual(3, failedAfterClear);
    }

    [TestMethod]
    public async Task IngestAsync_RejectsSameIdCanonicalTypeMutationWithoutChangingTheExistingRecord()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-type-mutation";
        var source = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            CanonicalType = "SITE_FACT",
            ItemType = "note",
            Text = "fact before mutation",
            Photos = "[\"2026-08-13/原图/sj-type-mutation/before.jpg\"]",
            OriginRef = phoneId,
            BusinessDate = "2026-08-13",
        });
        var queries = OpenQueries(database);
        var before = (await queries.GetAllAsync()).Single(item => item.Id == source.Id);
        var timelineBefore = await queries.GetTimelineAsync(source.Id);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        var newerStatusVersion = before.StatusUpdatedAtMillis + 1;

        SetUplink(
            remote,
            $$"""
            [{"id":"{{phoneId}}","item_type":"task","canonical_type":"WORK_TASK","text":"mutated task body",
              "photos":["2026-08-13/原图/sj-type-mutation/after.jpg"],"canonical_status":"IN_PROGRESS",
              "status_updated_at_ms":{{newerStatusVersion}},"due_at":"2026-08-14T09:00:00+08:00","due_updated_at_ms":{{newerStatusVersion}}}]
            """,
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");

        var rejected = await sync.IngestAsync();
        var after = (await queries.GetAllAsync()).Single(item => item.Id == source.Id);
        var timelineAfter = await queries.GetTimelineAsync(source.Id);

        Assert.AreEqual(1, rejected.FailedItems);
        Assert.IsTrue(rejected.Failures.Any(failure => failure.Reason.Contains("canonical_type", StringComparison.Ordinal)));
        Assert.AreEqual(before.CanonicalType, after.CanonicalType);
        Assert.AreEqual(before.ItemType, after.ItemType);
        Assert.AreEqual(before.Text, after.Text);
        Assert.AreEqual(before.Photos, after.Photos);
        Assert.AreEqual(before.CanonicalStatus, after.CanonicalStatus);
        Assert.AreEqual(before.StatusUpdatedAtMillis, after.StatusUpdatedAtMillis);
        Assert.AreEqual(before.DueAt, after.DueAt);
        Assert.AreEqual(timelineBefore.Count, timelineAfter.Count,
            "普通 snapshot 类型冲突必须在任何正文、附件、状态或时间字段落库前失败。升格只能走新 task ID 的 promote 关系。");
    }

    [TestMethod]
    public async Task IngestAsync_IsolatesBadItemAndLetsRecentClosedProceedWithFallbackResult()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(remote, """
            [{"id":"sj-close","item_type":"WORK_TASK","text":"待闭环","status":"OPEN"}]
            """);
        await sync.IngestAsync();

        SetUplink(
            remote,
            """
            [
              {"id":"sj-good","item_type":"SITE_FACT","text":"合法现场事实","photos":[],"status":"OPEN"},
              {"id":"sj-bad","item_type":"WORK_TASK","text":"路径不安全","photos":["../escape.jpg"],"status":"OPEN"}
            ]
            """,
            """
            [{"id":"sj-close","closed_at":"2026-08-08 11:00","result":""}]
            """);

        var result = await sync.IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id);

        Assert.AreEqual(1, result.FailedItems);
        Assert.AreEqual("note", items["sj-good"].ItemType);
        Assert.AreEqual("已闭环", items["sj-close"].Status);
        Assert.AreEqual("手机端已闭环（未填写说明）", items["sj-close"].Result);
        Assert.IsFalse(items.ContainsKey("sj-bad"));
        var logs = await database.GetEditLogsAsync();
        Assert.IsTrue(logs.Any(log => log.Source == "win-ingest" && log.Result == "failed"));
        Assert.IsTrue(logs.Any(log => log.Source == "win-sync" && log.ItemId == "sj-close"));
    }

    [TestMethod]
    public async Task IngestAsync_MapsAllFiveCanonicalTypesAndProtectsComputerExtensions()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var protectedTask = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑原文",
            Priority = "督办",
            NextAction = "电脑下一步",
            OriginRef = "sj-protected",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(remote, """
            [
              {"id":"sj-issue","item_type":"SITE_ISSUE","text":"安全问题","category":"安全","status":"OPEN"},
              {"id":"sj-fact","item_type":"SITE_FACT","text":"现场事实","status":"OPEN"},
              {"id":"sj-task","item_type":"WORK_TASK","text":"工作任务","status":"IN_PROGRESS"},
              {"id":"sj-note","item_type":"WORK_NOTE","text":"工作随手记","status":"OPEN"},
              {"id":"sj-reminder","item_type":"DAILY_REMINDER","text":"不入池","status":"OPEN"},
              {"id":"sj-protected","item_type":"WORK_TASK","text":"手机补充原文","status":"FOLLOW_UP","priority":"记录","next_action":"手机不能覆盖","planned_date":"2026-08-09"}
            ]
            """);

        var result = await sync.IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id);

        Assert.AreEqual(5, result.Inserted);
        Assert.AreEqual("issue", items["sj-issue"].ItemType);
        Assert.AreEqual("SITE_ISSUE", items["sj-issue"].CanonicalType);
        Assert.AreEqual("未处理", items["sj-issue"].Status);
        Assert.AreEqual("note", items["sj-fact"].ItemType);
        Assert.AreEqual("SITE_FACT", items["sj-fact"].CanonicalType);
        Assert.AreEqual("task", items["sj-task"].ItemType);
        Assert.AreEqual("WORK_TASK", items["sj-task"].CanonicalType);
        Assert.AreEqual("跟进中", items["sj-task"].Status);
        Assert.AreEqual("note", items["sj-note"].ItemType);
        Assert.AreEqual("WORK_NOTE", items["sj-note"].CanonicalType);
        Assert.AreEqual("DAILY_REMINDER", items["sj-reminder"].CanonicalType);
        Assert.AreEqual("task", items["sj-reminder"].ItemType);
        var protectedAfter = items[protectedTask.Id];
        Assert.AreEqual("督办", protectedAfter.Priority);
        Assert.AreEqual("电脑下一步", protectedAfter.NextAction);
        Assert.AreEqual("未处理", protectedAfter.Status);
        Assert.AreEqual("电脑原文", protectedAfter.Text);
        var protectedTimeline = await OpenQueries(database).GetTimelineAsync(protectedTask.Id);
        Assert.IsTrue(protectedTimeline.Any(entry => entry.Action == "append_text" && entry.Content == "手机补充原文"));
    }

    [TestMethod]
    public async Task IngestAsync_RejectsTraversalAndAbsolutePhotoPaths()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        SetUplink(remote, """
            [
              {"id":"sj-traversal","item_type":"WORK_TASK","text":"穿越","photos":["../bad.jpg"],"status":"OPEN"},
              {"id":"sj-absolute","item_type":"WORK_TASK","text":"绝对","photos":["C:\\secret.jpg"],"status":"OPEN"},
              {"id":"sj-unstripped-root","item_type":"WORK_TASK","text":"根目录残留","photos":["工地记录/2026-08-16/原图/a.jpg"],"status":"OPEN"},
              {"id":"sj-good","item_type":"WORK_TASK","text":"正常","photos":["原图/a.jpg"],"status":"OPEN"}
            ]
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(3, result.FailedItems);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("2026-08-08/原图/a.jpg", JsonDocument.Parse(items[0].Photos).RootElement[0].GetString());
    }

    [TestMethod]
    public async Task IngestAsync_ReadsDailyFallbackOnceAndNormalizesDailyPhotoPaths()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-08/2026-08-08.md",
            """
            ---
            generated_at: 2026-08-08T08:00:00+08:00
            ---
            ## 现场记录
            ### 现场问题 · 安全
            通道需加防护 ![](原图/record-1/a.jpg)
            ### 工作事项
            安排复查
            ## 仍需跟踪
            - 持续跟踪材料到场
            """);
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var second = await sync.IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();
        var log = await OpenQueries(database).GetByDateAsync(new DateOnly(2026, 8, 8));

        Assert.AreEqual(1, first.DailyLogsImported);
        Assert.AreEqual(0, second.DailyLogsImported);
        Assert.AreEqual(3, items.Count);
        Assert.AreEqual(
            "2026-08-08/原图/record-1/a.jpg",
            JsonDocument.Parse(items.Single(item => item.ItemType == "issue").Photos).RootElement[0].GetString());
        Assert.IsNotNull(log);
        Assert.IsTrue(JsonDocument.Parse(log.Sections).RootElement.TryGetProperty("现场记录", out _));
    }

    [TestMethod]
    public async Task IngestAsync_ParsesTheSharedAndroidMarkdownGoldenWithoutMergingCanonicalTypes()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-16/2026-08-16.md",
            ReadAndroidMarkdownGoldenFixture());

        var result = await CreateSync(database, remote).IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, result.DailyLogsImported);
        Assert.AreEqual(0, result.FailedItems);
        Assert.AreEqual(6, items.Count, "事实、问题、任务、工作记录、闭环和跟踪均必须被真实 Android grammar 提取。");
        Assert.AreEqual(1, items.Count(item => item.CanonicalType == "SITE_FACT"));
        Assert.AreEqual(2, items.Count(item => item.CanonicalType == "SITE_ISSUE"));
        Assert.AreEqual(2, items.Count(item => item.CanonicalType == "WORK_TASK"));
        Assert.AreEqual(1, items.Count(item => item.CanonicalType == "WORK_NOTE"));
        Assert.AreEqual(
            "2026-08-16/原图/issue-golden/01_bbbbbbbbbbbb.jpg",
            JsonDocument.Parse(items.Single(item => item.Text.Contains("临边防护缺失", StringComparison.Ordinal)).Photos)
                .RootElement[0].GetString());
        var closed = items.Single(item => item.Text.Contains("洞口防护缺失", StringComparison.Ordinal));
        Assert.AreEqual("DONE", closed.CanonicalStatus);
        Assert.AreEqual("已补齐洞口盖板。", closed.Result);
        var tracking = items.Single(item => item.Text.Contains("材料到场跟踪", StringComparison.Ordinal));
        Assert.AreEqual("FOLLOW_UP", tracking.CanonicalStatus);
    }

    [TestMethod]
    public async Task IngestAsync_ParsesTheSharedAndroidMarkdownCompletedGoldenWithSectionFiveRecovery()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-16/2026-08-16.md",
            ReadAndroidMarkdownCompletedGoldenFixture());
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, first.DailyLogsImported);
        Assert.AreEqual(0, first.FailedItems);
        Assert.AreEqual(7, items.Count, "事实、问题、任务、进展、两条已完成恢复项与工作记录。");
        Assert.AreEqual(2, first.AutoClosed, "「五、今日已完成」的两条记录均以 DONE 恢复。");
        var completed = items.Where(item => item.CanonicalStatus == "DONE"
            && (item.Text.Contains("材料到场跟踪", StringComparison.Ordinal)
                || item.Text.Contains("消防验收资料提交", StringComparison.Ordinal))).ToArray();
        Assert.AreEqual(2, completed.Length);
        var photoCompleted = items.Single(item => item.Text.Contains("消防验收资料提交", StringComparison.Ordinal));
        Assert.AreEqual("WORK_TASK", photoCompleted.CanonicalType);
        using (var photos = JsonDocument.Parse(photoCompleted.Photos))
        {
            Assert.AreEqual(
                "2026-08-16/原图/sj-completed-photo/01_photo.jpg",
                photos.RootElement[0].GetString());
        }
        Assert.IsTrue(items.Single(item => item.Text.Contains("材料到场跟踪", StringComparison.Ordinal)).Result.Contains("材料到场跟踪", StringComparison.Ordinal));

        // The recovery path must be idempotent: the daily hash advances once and a second
        // ingest skips the whole file without duplicating any DONE task.
        var repeated = await sync.IngestAsync();
        Assert.AreEqual(0, repeated.DailyLogsImported);
        Assert.AreEqual(7, (await OpenQueries(database).GetAllAsync()).Count);
    }

    [TestMethod]
    public async Task IngestAsync_SectionFiveClosesAnExistingOpenTaskInsteadOfDuplicating()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var open = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "材料到场跟踪",
            OriginRef = "sj-open-tracking",
        });
        // 金标夹具日期写死 2026-08-16，而匹配窗口是 created_at ≤ 日志日期（往前 30 天）。
        // 墙钟一过 08-16，按"现在"创建的 open 任务就比日志晚一天而匹配不上——把它钉回夹具当天，去掉对墙钟的依赖。
        await database.ExecuteAsync(
            "UPDATE items SET created_at='2026-08-16T08:00:00+08:00' WHERE id=$id",
            ("$id", open.Id));
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-16/2026-08-16.md",
            ReadAndroidMarkdownCompletedGoldenFixture());
        var sync = CreateSync(database, remote);

        var result = await sync.IngestAsync();
        var tasks = (await OpenQueries(database).GetAllAsync())
            .Where(item => item.Text.Contains("材料到场跟踪", StringComparison.Ordinal))
            .ToArray();

        Assert.AreEqual(1, tasks.Length, "已存在的 open task 必须被闭环，不得制造重复副本。");
        Assert.AreEqual(open.Id, tasks[0].Id);
        Assert.AreEqual("DONE", tasks[0].CanonicalStatus);
        Assert.IsFalse(string.IsNullOrWhiteSpace(tasks[0].Result));
        Assert.IsTrue(
            (await database.GetEditLogsAsync()).Any(log =>
                log.ItemId == open.Id && log.Result == "recovered" && log.Source == "win-ingest"),
            "匹配闭环必须留下 recovered 诊断。");
    }

    [TestMethod]
    public async Task IngestAsync_ClaimedCompletedTasksWithZeroSectionFiveExtractionFailWithoutAdvancingHash()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-17/2026-08-17.md",
            """
            ---
            date: 2026-08-17
            site_records: 1
            site_facts: 1
            site_issues: 0
            work_tasks: 0
            work_notes: 0
            completed_tasks: 2
            closed_issues: 0
            generated_at: 2026-08-17T09:30:00
            ---

            # 工作日志 2026-08-17

            ## 二、现场动态

            ### 【安全】1 条

            #### 【事实】基坑复查通过

            已核对。
            """);
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var retry = await sync.IngestAsync();

        Assert.AreEqual(0, first.DailyLogsImported, "声称有已完成任务但第五节提取为零时必须失败。");
        Assert.IsTrue(first.FailedItems >= 1);
        Assert.AreEqual(0, retry.DailyLogsImported, "失败不得推进日报 hash，下次必须重试。");
    }

    [TestMethod]
    public async Task IngestAsync_SectionFiveOnlyDocumentCreatesDeterministicDoneRecoveryItems()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-18/2026-08-18.md",
            """
            ---
            date: 2026-08-18
            site_records: 0
            site_facts: 0
            site_issues: 0
            work_tasks: 0
            work_notes: 0
            completed_tasks: 1
            closed_issues: 0
            generated_at: 2026-08-18T09:30:00
            ---

            # 工作日志 2026-08-18

            ## 五、今日已完成

            - 验收资料移交
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, result.DailyLogsImported);
        Assert.AreEqual(1, result.AutoClosed);
        var recovery = items.Single();
        Assert.AreEqual("WORK_TASK", recovery.CanonicalType);
        Assert.AreEqual("DONE", recovery.CanonicalStatus);
        Assert.AreEqual("验收资料移交", recovery.Result);
        Assert.IsTrue(recovery.Id.StartsWith("sj-", StringComparison.Ordinal));
        Assert.IsTrue(
            (await database.GetEditLogsAsync()).Any(log => log.Result == "recovered"),
            "未匹配的恢复项必须留下 fallback 诊断。");
    }

    [TestMethod]
    public async Task IngestAsync_ClaimedDailyRecordsWithZeroExtractionFailAndRetryButExplicitZeroFrontMatterSucceeds()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        const string malformedPath = "/工地记录/2026-08-17/2026-08-17.md";
        remote.SetText(
            malformedPath,
            """
            ---
            date: 2026-08-17
            site_records: 1
            site_facts: 1
            site_issues: 0
            work_tasks: 0
            work_notes: 0
            completed_tasks: 0
            closed_issues: 0
            ---

            # 工作日志 2026-08-17

            ## 二、现场动态

            ### 【安全】1 条
            """);
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var retry = await sync.IngestAsync();

        Assert.AreEqual(0, first.DailyLogsImported, "提取为零但 front matter 声称有记录时不得推进日报 hash。");
        Assert.AreEqual(1, first.FailedItems);
        Assert.AreEqual(0, retry.DailyLogsImported, "同一份未解析日报下次必须仍进入解析而非 hash skip。");
        Assert.AreEqual(1, retry.FailedItems);

        remote.Remove(malformedPath);
        remote.SetText(
            "/工地记录/2026-08-18/2026-08-18.md",
            """
            ---
            date: 2026-08-18
            site_records: 0
            site_facts: 0
            site_issues: 0
            work_tasks: 0
            work_notes: 0
            completed_tasks: 0
            closed_issues: 0
            ---

            # 工作日志 2026-08-18

            ## 一、今日工作概况

            本日无业务记录。
            """);

        var empty = await sync.IngestAsync();
        var emptyRepeated = await sync.IngestAsync();

        Assert.AreEqual(1, empty.DailyLogsImported, "front matter 明确所有业务计数为零的合法空日志可成功索引。");
        Assert.AreEqual(0, empty.FailedItems);
        Assert.AreEqual(0, emptyRepeated.DailyLogsImported);
    }

    [TestMethod]
    public async Task IngestAsync_WhenUplinkExists_IndexesDailyLogsButDoesNotExtractTheirItems()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-08/2026-08-08.md",
            """
            ## 现场记录
            ### 工作事项
            这条日报事项不应与上行并行摄取
            """);
        SetUplink(remote, """
            [{"id":"sj-uplink-only","item_type":"WORK_TASK","text":"上行权威事项","status":"OPEN"}]
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var queries = OpenQueries(database);
        var items = await queries.GetAllAsync();
        var dailyLog = await queries.GetByDateAsync(new DateOnly(2026, 8, 8));

        Assert.AreEqual(1, result.DailyLogsImported);
        Assert.IsNotNull(dailyLog);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("sj-uplink-only", items[0].Id);
    }

    [TestMethod]
    public async Task IngestAsync_AfterUplinkOnlyIndexesDaily_FallsBackToExtractWhenUplinkDisappears()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-09/2026-08-09.md",
            "## 现场记录\n### 工作事项\n日报兜底事项\n");
        SetUplink(remote, "[{\"id\":\"sj-uplink\",\"item_type\":\"WORK_TASK\",\"text\":\"上行事项\",\"status\":\"OPEN\"}]");
        var sync = CreateSync(database, remote);

        var indexed = await sync.IngestAsync();
        var indexedItems = await OpenQueries(database).GetAllAsync();
        remote.Remove("/工地记录/待办/上行.json");
        var extracted = await sync.IngestAsync();
        var repeated = await sync.IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, indexed.DailyLogsImported);
        Assert.IsFalse(indexedItems.Any(item => item.Text.Contains("日报兜底事项", StringComparison.Ordinal)));
        Assert.AreEqual(1, extracted.DailyLogsImported);
        Assert.IsTrue(items.Any(item => item.Text.Contains("日报兜底事项", StringComparison.Ordinal)));
        Assert.AreEqual(0, repeated.DailyLogsImported);
        Assert.AreEqual(2, items.Count);
    }

    [TestMethod]
    public async Task IngestAsync_DailyBadEntryDoesNotBlockGoodEntriesOrFutureRetries()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        const string path = "/工地记录/2026-08-10/2026-08-10.md";
        remote.SetText(
            path,
            """
            ## 现场记录
            ### 工作事项
            第一条可用事项
            ### 工作事项
            第二条坏照片 ![](../escape.jpg)
            ### 工作事项
            第三条可用事项
            """);
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var second = await sync.IngestAsync();
        var afterRetry = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(1, first.FailedItems);
        Assert.AreEqual(1, second.FailedItems);
        Assert.AreEqual(2, afterRetry.Count);

        remote.SetText(
            path,
            """
            ## 现场记录
            ### 工作事项
            第一条可用事项
            ### 工作事项
            第二条已修复 ![](原图/repaired.jpg)
            ### 工作事项
            第三条可用事项
            """);
        var repaired = await sync.IngestAsync();
        var finalItems = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(0, repaired.FailedItems);
        Assert.AreEqual(3, finalItems.Count);
        Assert.IsTrue(finalItems.Any(item => item.Text.Contains("第二条已修复", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SyncFromConfig_UsesTheLocalMappedFolderAsReadOnlyFallback()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var root = Path.Combine(Path.GetTempPath(), "SiteWindows.Core.Tests", Guid.NewGuid().ToString("N"));
        var siteRecordDirectory = Path.Combine(root, "site-records");
        var dateDirectory = Path.Combine(siteRecordDirectory, "2026-08-11");
        var configPath = Path.Combine(root, "config.json");
        Directory.CreateDirectory(dateDirectory);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dateDirectory, "2026-08-11.md"),
                "## 现场记录\n### 工作事项\n本地映射日报事项\n");
            await File.WriteAllTextAsync(
                configPath,
                JsonSerializer.Serialize(new
                {
                    data_dir = "./data",
                    site_record_dir = siteRecordDirectory,
                    webdav = new
                    {
                        enabled = false,
                        url = "",
                        username = "",
                        password = "",
                        downlink_path = "/工地记录/待办/下行.json",
                        mobile_path = "/工地记录/驾驶舱/手机快照.html",
                    },
                }));

            var sync = new SiteWindows.Core.SiteWindowsCoreFactory()
                .CreateSyncServiceFromConfig(database.Path, configPath);
            var ingest = await sync.IngestAsync();
            var export = await sync.ExportAsync();

            Assert.AreEqual(1, ingest.DailyLogsImported);
            Assert.IsFalse(export.DownlinkPutSucceeded);
            Assert.IsFalse(export.MobileSnapshotPutSucceeded);
            Assert.IsTrue(export.Errors.All(error => !error.Contains(siteRecordDirectory, StringComparison.Ordinal)));
            Assert.AreEqual(
                1,
                Directory.EnumerateFiles(siteRecordDirectory, "*", SearchOption.AllDirectories).Count(),
                "本地映射目录不得被导出流程写入。");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task IngestAsync_DailyClosureAndTrackingReuseTheBestMatchingSourceItem()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-09/2026-08-09.md",
            """
            ---
            generated_at: 2026-08-09T08:00:00+08:00
            ---
            ## 现场记录
            ### 现场问题 · 安全
            通道防护须整改
            ## 问题闭环
            - 通道防护须整改 —— 已加防护
            ## 仍需跟踪
            - 通道防护须整改
            """);

        await CreateSync(database, remote).IngestAsync();
        var issue = (await OpenQueries(database).GetAllAsync()).Single();
        var timeline = await OpenQueries(database).GetTimelineAsync(issue.Id);

        Assert.AreEqual("issue", issue.ItemType);
        Assert.AreEqual("已闭环", issue.Status);
        Assert.AreEqual("已加防护", issue.Result);
        Assert.IsTrue(timeline.Any(entry => entry.Action == "note" && entry.Content.Contains("仍需跟踪", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ExportAsync_RepackagesUnconfirmedEventsAndAcknowledgesEachKindOnlyFromUplink()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var newPcTask = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑端新建事项",
        });
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "同步任务",
            DueAt = "2026-08-10T10:00:00+08:00",
            RemindAt = "2026-08-10T08:00:00+08:00",
            OriginRef = "sj-task",
        });
        var due = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-11T10:00:00+08:00",
        }));
        var remind = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "2026-08-11T08:00:00+08:00",
        }));
        var closed = await writer.CloseAsync(task.Id, "手机已消费", CloseMode.Normal);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "升级来源" });
        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-13T10:00:00+08:00",
        });
        var expected = await database.GetOutboxAsync();
        Assert.AreEqual(6, expected.Count, "PC work notes now have their own create event.");
        CollectionAssert.AreEquivalent(
            new[] { "create", "due", "remind", "close", "promote" },
            expected.Select(row => row.Event).Distinct().ToArray());

        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        var firstExport = await sync.ExportAsync();
        var legacyDownlink = remote.Puts.Single(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal));
        using var firstBundle = JsonDocument.Parse(legacyDownlink.Content);

        Assert.IsFalse(firstExport.DownlinkPutSucceeded,
            "A deferred promote is a partial batch, not a successful downlink.");
        Assert.IsTrue(firstExport.Errors.Any(error => error.Contains("升格", StringComparison.Ordinal)));
        Assert.AreEqual(5, firstExport.EventsPackaged);
        Assert.AreEqual(5, firstBundle.RootElement.GetProperty("events").GetArrayLength());
        Assert.AreEqual("1.0", firstBundle.RootElement.GetProperty("schema_version").GetString());
        Assert.IsFalse(firstBundle.RootElement.GetProperty("events").EnumerateArray()
            .Any(value => value.GetProperty("event").GetString() == "promote"));
        Assert.IsTrue((await database.GetOutboxAsync()).All(row => row.Delivered == 0));

        SetUplink(
            remote,
            "[]",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        var capabilityIngest = await sync.IngestAsync();
        Assert.AreEqual(0, capabilityIngest.FailedItems);
        var persistedCapabilities = await ScalarTextAsync(
            database.Path,
            "SELECT v FROM meta WHERE k='item_pool_peer_capabilities'");
        StringAssert.Contains(persistedCapabilities, "\"canonical_five_types\":true");

        // The capability declaration is a real observation, and an uploader echoes its own
        // extension declaration. A second read observes the peer's response before any
        // previously deferred five-type/promote event is released.
        SetUplink(
            remote,
            "[]",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");
        await sync.IngestAsync();

        var secondExport = await sync.ExportAsync();
        var downlinks = remote.Puts.Where(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal)).ToArray();
        using var secondBundle = JsonDocument.Parse(downlinks[^1].Content);
        Assert.IsTrue(secondExport.DownlinkPutSucceeded, string.Join(Environment.NewLine, secondExport.Errors));
        Assert.AreEqual(6, secondExport.EventsPackaged);
        Assert.AreEqual(2, downlinks.Length);
        Assert.AreEqual(6, secondBundle.RootElement.GetProperty("events").GetArrayLength());
        AssertExportedEventsMatchRows(secondBundle.RootElement, expected);

        SetUplink(
            remote,
            $$"""
            [
              {"id":"sj-task","item_type":"WORK_TASK","text":"同步任务","status":"DONE","due_at":"{{due.DueAt}}","due_updated_at":"{{due.DueUpdatedAt}}","remind_at":"{{remind.RemindAt}}","remind_updated_at":"{{remind.RemindUpdatedAt}}"},
              {"id":"{{note.Id}}","item_type":"note","canonical_type":"WORK_NOTE","text":"升级来源","status":"OPEN","archived":true,"promoted_to":"{{promotion.Task.Id}}"},
              {"id":"{{promotion.Task.Id}}","item_type":"WORK_TASK","canonical_type":"WORK_TASK","text":"升级来源","status":"OPEN","promoted_from":"{{note.Id}}"}
            ]
            """,
            $$"""
            [{"id":"sj-task","closed_at":"{{closed.ClosedAt}}","result":"手机已消费"}]
            """,
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""");

        var firstIngest = await sync.IngestAsync();
        var partiallyAcknowledged = await database.GetOutboxAsync();

        Assert.AreEqual(5, firstIngest.Acknowledged);
        Assert.AreEqual(
            0,
            partiallyAcknowledged.Single(row => row.Event == "create" && row.ItemId == newPcTask.Id).Delivered,
            "上行中的 sj-task 不能确认本机 pc-* 创建事件。");
        Assert.IsTrue(partiallyAcknowledged.Where(row => row.ItemId != newPcTask.Id).All(row => row.Delivered == 1));

        var retryExport = await sync.ExportAsync();
        var retryDownlink = remote.Puts.Last(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal));
        using var retryBundle = JsonDocument.Parse(retryDownlink.Content);
        Assert.AreEqual(1, retryExport.EventsPackaged);
        Assert.AreEqual(newPcTask.Id, retryBundle.RootElement.GetProperty("events")[0].GetProperty("item_id").GetString());

        SetUplink(
            remote,
            $$"""
            [{"id":"{{newPcTask.Id}}","item_type":"WORK_TASK","text":"电脑端新建事项","status":"OPEN"}]
            """);

        var finalIngest = await sync.IngestAsync();
        var acknowledged = await database.GetOutboxAsync();

        Assert.AreEqual(1, finalIngest.Acknowledged);
        Assert.IsTrue(acknowledged.All(row => row.Delivered == 1));
        Assert.AreEqual(
            6,
            (await database.GetEditLogsAsync()).Count(log => log.Source == "win-sync" && log.Field == "delivered" && log.NewValue == "1"));
    }

    [TestMethod]
    public async Task IngestAsync_PromoteAckRequiresTheBidirectionalCanonicalSourceAndTargetRelation()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var source = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "SITE_FACT",
            Text = "source fact",
            OriginRef = "sj-promote-source",
        });
        var promotion = await writer.PromoteAsync(source.Id, new PromotionDraft
        {
            DueAt = "2026-08-14T09:00:00+08:00",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";

        // Same event.item_id and target type are insufficient: an unrelated task must never ACK
        // the source relation or let the PC drop the promote outbox row.
        SetUplink(
            remote,
            $$"""
            [{"id":"{{promotion.Task.Id}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"source fact","promoted_from":"wrong-source"}]
            """,
            capabilities: capabilities);
        var wrongRelation = await sync.IngestAsync();
        Assert.AreEqual(0, wrongRelation.Acknowledged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "promote").Delivered);

        // A target relation without its archived canonical source is also not an acknowledgement.
        SetUplink(
            remote,
            $$"""
            [{"id":"{{promotion.Task.Id}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"source fact","promoted_from":"sj-promote-source"}]
            """,
            capabilities: capabilities);
        var missingSource = await sync.IngestAsync();
        Assert.AreEqual(0, missingSource.Acknowledged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "promote").Delivered);

        SetUplink(
            remote,
            $$"""
            [
              {"id":"sj-promote-source","item_type":"note","canonical_type":"SITE_FACT","canonical_status":"OPEN","text":"source fact","archived":true,"promoted_to":"{{promotion.Task.Id}}"},
              {"id":"{{promotion.Task.Id}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"source fact","promoted_from":"sj-promote-source"}
            ]
            """,
            capabilities: capabilities);
        var accepted = await sync.IngestAsync();

        Assert.AreEqual(1, accepted.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "promote").Delivered);
    }

    [TestMethod]
    public async Task IngestAsync_AndroidLocalPromotionFixturePersistsTheWholeBidirectionalRelationAtomically()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText("/工地记录/待办/上行.json", ReadAndroidLocalPromotionUplinkFixture());
        var sync = CreateSync(database, remote);

        var first = await sync.IngestAsync();
        var rows = (await OpenQueries(database).GetAllAsync())
            .Where(item => item.Id is "sj-local-promote-fact" or "sj-local-promote-task")
            .ToDictionary(item => item.Id, StringComparer.Ordinal);

        Assert.AreEqual(0, first.FailedItems, string.Join(Environment.NewLine, first.Failures));
        Assert.AreEqual(2, first.Inserted);
        var source = rows["sj-local-promote-fact"];
        var target = rows["sj-local-promote-task"];
        Assert.AreEqual("SITE_FACT", source.CanonicalType);
        Assert.AreEqual(1, source.Archived);
        Assert.AreEqual(target.Id, source.PromotedTo);
        Assert.AreEqual("WORK_TASK", target.CanonicalType);
        Assert.AreEqual(source.Id, target.PromotedFrom);

        var replay = await sync.IngestAsync();
        var replayRows = (await OpenQueries(database).GetAllAsync())
            .Where(item => item.Id is "sj-local-promote-fact" or "sj-local-promote-task")
            .ToArray();
        Assert.AreEqual(0, replay.FailedItems, string.Join(Environment.NewLine, replay.Failures));
        Assert.AreEqual(2, replayRows.Length, "A replay must not duplicate either side of the promotion relation.");
    }

    [TestMethod]
    public async Task IngestAsync_RejectsIncompleteOrMismatchedAndroidPromotionRelationWithoutPartialWrites()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";

        // The source declares a promotion, but its counterpart is absent. It is an invalid
        // relationship, not an ordinary archive and must leave no source row behind.
        SetUplink(
            remote,
            """
            [{"id":"sj-incomplete-source","item_type":"note","canonical_type":"SITE_FACT","text":"source","canonical_status":"OPEN","archived":true,"promoted_to":"sj-missing-target","promoted_from":""}]
            """,
            capabilities: capabilities);
        var missing = await sync.IngestAsync();
        Assert.IsTrue(missing.FailedItems > 0);
        Assert.AreEqual("0", await ScalarTextAsync(database.Path, "SELECT COUNT(*) FROM items WHERE id='sj-incomplete-source'"));

        // Both rows are present but the target points at a different source. Validation occurs
        // before either write, so no half-created source or target can escape the batch.
        SetUplink(
            remote,
            """
            [
              {"id":"sj-mismatch-source","item_type":"note","canonical_type":"WORK_NOTE","text":"source","canonical_status":"OPEN","archived":true,"promoted_to":"sj-mismatch-target","promoted_from":""},
              {"id":"sj-mismatch-target","item_type":"task","canonical_type":"WORK_TASK","text":"target","canonical_status":"OPEN","archived":false,"promoted_to":"","promoted_from":"sj-other-source"}
            ]
            """,
            capabilities: capabilities);
        var mismatch = await sync.IngestAsync();
        Assert.IsTrue(mismatch.FailedItems > 0);
        Assert.AreEqual("0", await ScalarTextAsync(database.Path,
            "SELECT COUNT(*) FROM items WHERE id IN ('sj-mismatch-source','sj-mismatch-target')"));
    }

    [TestMethod]
    public async Task ExportAsync_FailedPutLeavesOutboxForTheNextRetry()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "失败重试",
            DueAt = "2026-08-10T10:00:00+08:00",
        });
        var remote = new FakeRemoteStore { FailNextPutMessage = "temporary failure" };
        var sync = CreateSync(database, remote);

        var failed = await sync.ExportAsync();
        var retried = await sync.ExportAsync();

        Assert.IsFalse(failed.DownlinkPutSucceeded);
        Assert.IsTrue(retried.DownlinkPutSucceeded);
        Assert.AreEqual(1, failed.EventsPackaged);
        Assert.AreEqual(1, retried.EventsPackaged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single().Delivered);
    }

    [TestMethod]
    public async Task ExportAsync_PrunesOnlyDeliveredEventsOlderThanThirtyDays()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES($at, 'create', 'pc-old', '{}', 1)",
            ("$at", "2020-01-01T00:00:00+08:00"));
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES($at, 'create', 'pc-pending', '{}', 0)",
            ("$at", "2020-01-01T00:00:00+08:00"));
        var remote = new FakeRemoteStore();

        var result = await CreateSync(database, remote).ExportAsync();
        var rows = await database.GetOutboxAsync();

        Assert.AreEqual(1, result.PrunedEvents);
        Assert.IsFalse(result.DownlinkPutSucceeded, "A malformed pending outbox row must not be reported as a successful upload.");
        Assert.IsTrue(result.Errors.Any(error => error.Contains("不能安全下行", StringComparison.Ordinal)));
        Assert.AreEqual("pc-pending", rows.Single().ItemId);
        Assert.AreEqual(0, rows.Single().Delivered);
        Assert.IsTrue((await database.GetEditLogsAsync()).Any(log => log.Table == "sync_outbox" && log.Operation == "delete"));
    }

    [TestMethod]
    public async Task ExportAsync_DefersCancelledCreatePromoteAndCloseForLegacyPeerAndSendsThemToFullPeer()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        // A CANCELLED create is a terminal lifecycle observation; the create payload and its
        // paired close event must both wait for the six-status capability.
        var cancelledCreate = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "手机端直接取消",
            CanonicalStatus = "CANCELLED",
            Result = "取消说明",
        });
        var closeTarget = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "电脑端终止",
            OriginRef = "sj-terminate-close",
        });
        await writer.CloseAsync(closeTarget.Id, "终止原因", CloseMode.Terminate);
        // A promote row whose target asserts CANCELLED is a lifecycle payload too.  The writer
        // always promotes to OPEN, so the gate is exercised with the raw outbox row like the
        // malformed-payload export tests do.
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES($at, 'promote', $itemId, $payload, 0)",
            ("$at", "2026-08-13T10:00:00+08:00"),
            ("$itemId", "pc-cancelled-promote"),
            ("$payload", $$"""
                {"from_note":"sj-cancelled-source","source_item_type":"note","source_canonical_type":"WORK_NOTE",
                 "item_type":"task","canonical_type":"WORK_TASK","canonical_status":"CANCELLED",
                 "text":"promoted then cancelled","photos":[],"rectify_photos":[],
                 "business_date":"2026-08-13","created_at":"2026-08-13T09:00:00+08:00","created_at_ms":1786582860000,
                 "updated_at":"2026-08-13T09:00:00+08:00","updated_at_ms":1786582860000,
                 "status_updated_at_ms":1786582860000}
                """));
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        var legacyExport = await sync.ExportAsync();
        var legacyBundle = JsonDocument.Parse(
            remote.Puts.Single(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal)).Content);

        Assert.IsFalse(legacyExport.DownlinkPutSucceeded, "A CANCELLED lifecycle event must not reach a legacy peer.");
        Assert.IsTrue(legacyExport.Errors.Any(error => error.Contains("六状态", StringComparison.Ordinal)));
        Assert.IsTrue(legacyExport.Errors.Any(error => error.Contains("CANCELLED 生命周期", StringComparison.Ordinal)));
        Assert.AreEqual(0, legacyBundle.RootElement.GetProperty("events").GetArrayLength());
        Assert.IsTrue((await database.GetOutboxAsync()).All(row => row.Delivered == 0));

        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        SetUplink(remote, "[]", capabilities: capabilities);
        await sync.IngestAsync();
        SetUplink(remote, "[]", capabilities: capabilities);
        await sync.IngestAsync();

        var fullExport = await sync.ExportAsync();
        var fullBundle = JsonDocument.Parse(
            remote.Puts.Last(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal)).Content);

        Assert.IsTrue(fullExport.DownlinkPutSucceeded, string.Join(Environment.NewLine, fullExport.Errors));
        var events = fullBundle.RootElement.GetProperty("events").EnumerateArray().ToArray();
        var cancelledCreateEvent = events.Single(value => value.GetProperty("event").GetString() == "create"
            && value.GetProperty("item_id").GetString() == cancelledCreate.Id);
        Assert.AreEqual(
            "CANCELLED",
            cancelledCreateEvent.GetProperty("payload").GetProperty("canonical_status").GetString());
        var cancelledCloseEvent = events.Single(value => value.GetProperty("event").GetString() == "close"
            && value.GetProperty("item_id").GetString() == "sj-terminate-close");
        Assert.AreEqual(
            "CANCELLED",
            cancelledCloseEvent.GetProperty("payload").GetProperty("canonical_status").GetString());
        Assert.AreEqual(
            "终止原因",
            cancelledCloseEvent.GetProperty("payload").GetProperty("result").GetString());
        var cancelledPromoteEvent = events.Single(value => value.GetProperty("event").GetString() == "promote"
            && value.GetProperty("item_id").GetString() == "pc-cancelled-promote");
        Assert.AreEqual(
            "CANCELLED",
            cancelledPromoteEvent.GetProperty("payload").GetProperty("canonical_status").GetString());
        Assert.AreEqual(
            "sj-terminate-close",
            cancelledCloseEvent.GetProperty("item_id").GetString(),
            "The close event targets the mobile counterpart id, not the local pc-* row.");
    }

    [TestMethod]
    public async Task ExportAsync_TerminalStatusOutboxRowCanNeverBypassTheCloseContract()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        // A full-capability peer still must not receive DONE/CANCELLED through an ordinary status
        // event: terminal lifecycle is the close contract and carries result/closed_at.
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES($at, 'status', $itemId, $payload, 0)",
            ("$at", "2026-08-13T10:00:00+08:00"),
            ("$itemId", "sj-terminal-bypass"),
            ("$payload", """{"status":"已闭环","canonical_status":"DONE","status_updated_at_ms":1786586460000}"""));
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        SetUplink(remote, "[]", capabilities: capabilities);
        await sync.IngestAsync();
        SetUplink(remote, "[]", capabilities: capabilities);
        await sync.IngestAsync();

        var result = await sync.ExportAsync();
        var bundle = JsonDocument.Parse(
            remote.Puts.Last(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal)).Content);

        Assert.IsFalse(result.DownlinkPutSucceeded, "A terminal status row must be deferred, never packaged.");
        Assert.IsTrue(result.Errors.Any(error => error.Contains("status 事件必须是带独立毫秒版本的非终态 lifecycle", StringComparison.Ordinal)));
        Assert.AreEqual(0, bundle.RootElement.GetProperty("events").GetArrayLength());
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "status").Delivered);
    }

    [TestMethod]
    public async Task ExportAsync_MobileSnapshotContainsEveryUnclosedItemAndNoConfigurationSecret()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "Snapshot fields",
            NextAction = "Review drawing",
            DueAt = "2026-08-12T09:00:00+08:00",
        });
        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "在办事项" });
        var closed = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "已结事项" });
        await writer.CloseAsync(closed.Id, "完成", CloseMode.Normal);
        var remote = new FakeRemoteStore();
        var sync = new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(
            database.Path,
            remote,
            new SyncOptions { DataDirectory = "credential-not-for-html", SiteRecordDirectory = "password-not-for-html" });

        var result = await sync.ExportAsync();
        var html = Encoding.UTF8.GetString(remote.Puts.Single(put => put.Path.EndsWith("手机快照.html", StringComparison.Ordinal)).Content);

        Assert.IsTrue(result.MobileSnapshotPutSucceeded);
        StringAssert.Contains(html, "<style>");
        StringAssert.Contains(html, "Review drawing");
        StringAssert.Contains(html, "2026-08-12T09:00:00+08:00");
        StringAssert.Contains(html, "在办事项");
        Assert.IsFalse(html.Contains("已结事项", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("credential-not-for-html", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("password-not-for-html", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SyncAsync_KeepsNextStepsPcPrivateAndSnapshotShowsOnlyProgress()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "private checklist",
            NextAction = "legacy single should not display",
        });
        await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["next_steps"] = "[{\"text\":\"local checked\",\"done\":1,\"done_at\":\"2026-08-08T09:00:00+08:00\"},{\"text\":\"local pending\",\"done\":0,\"done_at\":\"\"}]",
        }));
        var remote = new FakeRemoteStore();
        SetUplink(remote, $$"""
            [{"id":"{{task.Id}}","item_type":"WORK_TASK","text":"private checklist","status":"OPEN","next_steps":[{"text":"phone must be ignored","done":0,"done_at":""}]}]
            """);
        var sync = CreateSync(database, remote);

        await sync.IngestAsync();
        await sync.ExportAsync();

        var current = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id);
        using var persisted = JsonDocument.Parse(current.NextSteps);
        Assert.AreEqual("local checked", persisted.RootElement[0].GetProperty("text").GetString());
        var downlink = Encoding.UTF8.GetString(remote.Puts.Single(put => put.Path.EndsWith("下行.json", StringComparison.Ordinal)).Content);
        Assert.IsFalse(downlink.Contains("\"next_steps\"", StringComparison.Ordinal));
        var html = Encoding.UTF8.GetString(remote.Puts.Single(put => put.Path.EndsWith("手机快照.html", StringComparison.Ordinal)).Content);
        StringAssert.Contains(html, "1/2");
        Assert.IsFalse(html.Contains("local checked", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("local pending", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("phone must be ignored", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("legacy single should not display", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task IngestAsync_CanonicalFiveTypesRemainDistinctInsteadOfUsingLegacyNoteProjection()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        SetUplink(
            remote,
            """
            [
              {"id":"sj-reminder","item_type":"task","canonical_type":"DAILY_REMINDER","text":"daily reminder","status":"OPEN","due_at":"2026-08-14T08:00:00.000+08:00","created_at":"2026-08-13T07:00:00.000+08:00"},
              {"id":"sj-fact","item_type":"note","canonical_type":"SITE_FACT","text":"site fact","created_at":"2026-08-13T07:01:00.000+08:00"},
              {"id":"sj-issue","item_type":"issue","canonical_type":"SITE_ISSUE","text":"site issue","category":"安全","status":"FOLLOW_UP","created_at":"2026-08-13T07:02:00.000+08:00"},
              {"id":"sj-task","item_type":"task","canonical_type":"WORK_TASK","text":"work task","status":"IN_PROGRESS","created_at":"2026-08-13T07:03:00.000+08:00"},
              {"id":"sj-note","item_type":"note","canonical_type":"WORK_NOTE","text":"work note","created_at":"2026-08-13T07:04:00.000+08:00"}
            ]
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var types = (await OpenQueries(database).GetAllAsync())
            .Where(item => item.Id.StartsWith("sj-", StringComparison.Ordinal))
            .ToDictionary(item => item.Id, item => item.CanonicalType, StringComparer.Ordinal);

        Assert.AreEqual(0, result.FailedItems);
        CollectionAssert.AreEquivalent(
            new[] { "DAILY_REMINDER", "SITE_FACT", "SITE_ISSUE", "WORK_TASK", "WORK_NOTE" },
            types.Values.ToArray());
    }

    [TestMethod]
    public async Task IngestAsync_PhotoPresenceKeepsAbsentFieldsAndHonorsExplicitClear()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(
            remote,
            """
            [{"id":"sj-photo-presence","item_type":"issue","canonical_type":"SITE_ISSUE","text":"","category":"安全","status":"OPEN","photos":["2026-08-13/original.jpg"],"rectify_photos":["2026-08-13/rectify.jpg"],"created_at":"2026-08-13T07:00:00+08:00"}]
            """);

        await sync.IngestAsync();
        var inserted = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == "sj-photo-presence");
        Assert.AreEqual("[\"2026-08-13/original.jpg\"]", inserted.Photos);
        Assert.AreEqual("[\"2026-08-13/rectify.jpg\"]", inserted.RectifyPhotos);

        SetUplink(
            remote,
            """
            [{"id":"sj-photo-presence","item_type":"issue","canonical_type":"SITE_ISSUE","text":"","category":"安全","status":"OPEN","created_at":"2026-08-13T07:00:00+08:00"}]
            """,
            generatedAt: "2026-08-13T08:00:00+08:00");
        await sync.IngestAsync();
        var absent = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == "sj-photo-presence");
        Assert.AreEqual(inserted.Photos, absent.Photos, "An absent photos field is a no-op.");
        Assert.AreEqual(inserted.RectifyPhotos, absent.RectifyPhotos, "An absent rectify_photos field is a no-op.");

        SetUplink(
            remote,
            """
            [{"id":"sj-photo-presence","item_type":"issue","canonical_type":"SITE_ISSUE","text":"","category":"安全","status":"OPEN","photos":null,"rectify_photos":[],"created_at":"2026-08-13T07:00:00+08:00"}]
            """,
            generatedAt: "2026-08-13T09:00:00+08:00");
        await sync.IngestAsync();
        var cleared = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == "sj-photo-presence");
        Assert.AreEqual("[]", cleared.Photos);
        Assert.AreEqual("[]", cleared.RectifyPhotos);
    }

    [TestMethod]
    public async Task IngestAsync_AcceptsPurePhotoCanonicalRecordsButRejectsAnEmptyRecordWithoutAttachments()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        SetUplink(
            remote,
            """
            [
              {"id":"sj-photo-fact","item_type":"note","canonical_type":"SITE_FACT","text":"","photos":["2026-08-16/原图/sj-photo-fact/01_fact.jpg"],"created_at":"2026-08-16T09:00:00+08:00"},
              {"id":"sj-photo-issue","item_type":"issue","canonical_type":"SITE_ISSUE","text":"","category":"安全","photos":["2026-08-16/原图/sj-photo-issue/01_issue.jpg"],"created_at":"2026-08-16T09:00:00+08:00"},
              {"id":"sj-photo-note","item_type":"note","canonical_type":"WORK_NOTE","text":"","photos":["2026-08-16/原图/sj-photo-note/01_note.jpg"],"created_at":"2026-08-16T09:00:00+08:00"},
              {"id":"sj-empty-record","item_type":"note","canonical_type":"WORK_NOTE","text":"","created_at":"2026-08-16T09:00:00+08:00"}
            ]
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var items = (await OpenQueries(database).GetAllAsync()).ToDictionary(item => item.Id);

        Assert.AreEqual(3, result.Inserted);
        Assert.AreEqual(1, result.FailedItems);
        Assert.IsFalse(items.ContainsKey("sj-empty-record"));
        Assert.AreEqual("", items["sj-photo-fact"].Text);
        Assert.AreEqual("", items["sj-photo-issue"].Text);
        Assert.AreEqual("", items["sj-photo-note"].Text);
        using var issuePhotos = JsonDocument.Parse(items["sj-photo-issue"].Photos);
        CollectionAssert.AreEqual(
            new[] { "2026-08-16/原图/sj-photo-issue/01_issue.jpg" },
            issuePhotos.RootElement.EnumerateArray().Select(photo => photo.GetString()).ToArray());
    }

    [TestMethod]
    public async Task IngestAsync_GoldenMobileTombstoneWinsOverStaleSnapshotAndRepeatedDeleteIsSuccessful()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        SetUplink(
            remote,
            """[{"id":"sj-golden-delete","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"before delete","created_at_ms":1786841999000,"updated_at_ms":1786841999000}]""",
            capabilities: capabilities);
        Assert.AreEqual(0, (await sync.IngestAsync()).FailedItems);

        remote.SetText("/工地记录/待办/上行.json", ReadGoldenDeleteFixture());
        var deleted = await sync.IngestAsync();
        var archived = (await OpenQueries(database).GetAllAsync()).Single(row => row.Id == "sj-golden-delete");

        Assert.AreEqual(0, deleted.FailedItems);
        Assert.AreEqual(1, archived.Archived);
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));

        SetUplink(
            remote,
            """[{"id":"sj-golden-delete","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"stale replay","created_at_ms":1786841999000,"updated_at_ms":1786841999000}]""",
            capabilities: capabilities);
        var stale = await sync.IngestAsync();

        Assert.AreEqual(1, stale.FailedItems, "A stale full snapshot must report that it was not allowed to resurrect a tombstone.");
        Assert.AreEqual(1, (await OpenQueries(database).GetAllAsync()).Single(row => row.Id == "sj-golden-delete").Archived);

        remote.SetText("/工地记录/待办/上行.json", ReadGoldenDeleteFixture());
        var repeated = await sync.IngestAsync();
        Assert.AreEqual(0, repeated.FailedItems, "Repeated delete is idempotent, not a partial ingest.");
    }

    [TestMethod]
    public async Task IngestAsync_MobileTombstoneCannotDeleteAnEqualOrNewerLiveRecord()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string itemId = "sj-live-delete-lww";
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetUplink(
            remote,
            $$"""[{"id":"{{itemId}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"live at 200","created_at_ms":100,"updated_at_ms":200}]""",
            capabilities: capabilities);
        Assert.AreEqual(0, (await sync.IngestAsync()).FailedItems);

        foreach (var staleOrEqualDelete in new[] { 100L, 200L })
        {
            SetUplink(
                remote,
                "[]",
                capabilities: capabilities,
                tombstones: $$"""[{"id":"{{itemId}}","deleted_at_ms":{{staleOrEqualDelete}},"origin":"mobile","last_known_type":"WORK_TASK"}]""");
            var rejected = await sync.IngestAsync();

            Assert.AreEqual(1, rejected.FailedItems, "deleted_at_ms <= live updated_at_ms must be a diagnosed conflict.");
            Assert.AreEqual(0, (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == itemId).Archived);
            Assert.AreEqual(0L, await database.GetCountAsync("mobile_tombstones"), "Stale delete must not become a winning mobile tombstone.");
            Assert.AreEqual(0L, await database.GetCountAsync("tombstones"), "Stale delete must not emit a C2C entity delete.");
        }

        SetUplink(
            remote,
            "[]",
            capabilities: capabilities,
            tombstones: $$"""[{"id":"{{itemId}}","deleted_at_ms":300,"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var accepted = await sync.IngestAsync();

        Assert.AreEqual(0, accepted.FailedItems);
        Assert.AreEqual(1, (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == itemId).Archived);
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_tombstones"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task IngestAsync_UnknownMobileDeletePersistsBeforeCreateAndPreventsLaterReplay()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";

        SetUplink(
            remote,
            "[]",
            capabilities: capabilities,
            tombstones: """[{"id":"sj-delete-before-create","deleted_at_ms":1786842000123,"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var unknownDelete = await sync.IngestAsync();

        Assert.AreEqual(0, unknownDelete.FailedItems, "Unknown first delete must persist rather than become a partial failure.");
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_tombstones"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"), "未知 mobile 删除也必须成为可传播的 C2C 删除墓碑。");
        Assert.AreEqual(
            "1",
            await ScalarTextAsync(
                database.Path,
                "SELECT COUNT(*) FROM replication_ops WHERE tbl='items' AND item_id='sj-delete-before-create' AND field='$entity' AND kind='delete'"),
            "未知 mobile 删除必须写 C2C entity-delete journal。");
        Assert.IsFalse((await OpenQueries(database).GetAllAsync()).Any(row => row.Id == "sj-delete-before-create"));

        SetUplink(
            remote,
            """[{"id":"sj-delete-before-create","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"stale create","created_at_ms":1786841999000,"updated_at_ms":1786841999000}]""",
            capabilities: capabilities);
        var staleCreate = await sync.IngestAsync();

        Assert.AreEqual(1, staleCreate.FailedItems, "A stored tombstone must reject an old create replay instead of reviving it.");
        Assert.IsFalse((await OpenQueries(database).GetAllAsync()).Any(row => row.Id == "sj-delete-before-create"));

        SetUplink(
            remote,
            "[]",
            capabilities: capabilities,
            tombstones: """[{"id":"sj-delete-before-create","deleted_at_ms":1786842000123,"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var repeated = await sync.IngestAsync();
        Assert.AreEqual(0, repeated.FailedItems);
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_tombstones"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual(
            "1",
            await ScalarTextAsync(
                database.Path,
                "SELECT COUNT(*) FROM replication_ops WHERE tbl='items' AND item_id='sj-delete-before-create' AND field='$entity' AND kind='delete'"),
            "重复 delete 不得重写 C2C entity-delete journal。");
    }

    [TestMethod]
    public async Task IngestAsync_DeleteOutboxStaysDeferredForLegacyThenAcknowledgesOnlyAnEqualOrNewerMobileTombstone()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "PC delete acknowledgement",
            OriginRef = "sj-delete-ack",
        });
        await writer.DeleteAsync(item.Id);
        var delete = (await database.GetOutboxAsync()).Single(row => row.Event == "delete");
        using var deletePayload = JsonDocument.Parse(delete.Payload);
        var deletedAtMillis = deletePayload.RootElement.GetProperty("deleted_at_ms").GetInt64();
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        var deferred = await sync.ExportAsync();
        Assert.IsFalse(deferred.DownlinkPutSucceeded);
        Assert.IsTrue(deferred.Errors.Any(error => error.Contains("tombstone", StringComparison.Ordinal)));
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").Delivered);

        SetUplink(
            remote,
            "[]",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""",
            tombstones: $$"""[{"id":"sj-delete-ack","deleted_at_ms":{{deletedAtMillis - 1}},"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var staleAck = await sync.IngestAsync();
        Assert.AreEqual(0, staleAck.Acknowledged);
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").Delivered);

        SetUplink(
            remote,
            "[]",
            capabilities: """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""",
            tombstones: $$"""[{"id":"sj-delete-ack","deleted_at_ms":{{deletedAtMillis}},"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var acknowledged = await sync.IngestAsync();

        Assert.AreEqual(1, acknowledged.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").Delivered);
    }

    [TestMethod]
    public async Task DeleteAsync_AfterCreateAckAndOutboxPruningStillQueuesAndAcknowledgesMobileTombstone()
    {
        // A PC-created common record is still a mobile counterpart after its original create
        // outbox row has been acknowledged and pruned.  Delete must not infer that relationship
        // from the volatile 30-day outbox retention window.
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "persisted mobile counterpart",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";

        SetUplink(
            remote,
            $$"""[{"id":"{{item.Id}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"persisted mobile counterpart"}]""",
            capabilities: capabilities);
        var createAck = await sync.IngestAsync();
        Assert.AreEqual(1, createAck.Acknowledged);
        Assert.AreEqual("1", await ScalarTextAsync(
            database.Path,
            "SELECT COUNT(*) FROM mobile_counterparts WHERE local_item_id='" + item.Id + "'"));

        // Simulate normal outbox retention having already removed the delivered create row.
        await database.ExecuteAsync("DELETE FROM sync_outbox WHERE item_id=$id", ("$id", item.Id));
        await writer.DeleteAsync(item.Id);

        var delete = (await database.GetOutboxAsync()).Single(row => row.Event == "delete");
        using var payload = JsonDocument.Parse(delete.Payload);
        var deletedAtMillis = payload.RootElement.GetProperty("deleted_at_ms").GetInt64();
        Assert.AreEqual(item.Id, delete.ItemId);

        SetUplink(
            remote,
            "[]",
            capabilities: capabilities,
            tombstones: $$"""[{"id":"{{item.Id}}","deleted_at_ms":{{deletedAtMillis}},"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var deleteAck = await sync.IngestAsync();

        Assert.AreEqual(1, deleteAck.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").Delivered);
    }

    [TestMethod]
    public async Task DeleteAsync_SameClockUpdateThenDeleteProducesTheSharedGoldenTombstoneAndAcks()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        using var golden = JsonDocument.Parse(ReadUpdateDeleteGoldenFixture());
        var live = golden.RootElement.GetProperty("live_record");
        var liveUpdatedAtMillis = live.GetProperty("updated_at_ms").GetInt64();
        var deletedAtMillis = golden.RootElement.GetProperty("tombstones")[0].GetProperty("deleted_at_ms").GetInt64();
        Assert.AreEqual(liveUpdatedAtMillis + 1, deletedAtMillis,
            "The shared golden must prove deleted_at_ms > live.updated_at_ms.");

        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "same-clock update then delete",
            OriginRef = "sj-clock-delete",
        });
        // Fixture live clock is 2026-08-16T09:00:00.123+08:00. Delete uses SiteClock
        // (no injection): after that instant, produced deleted_at_ms exceeds the golden
        // value. Keep LWW (strictly newer) + ACK convergence; do not exact-match the stamp.
        await database.ExecuteAsync(
            "UPDATE items SET updated_at_ms=$v, status_updated_at_ms=$v, due_updated_at_ms=$v, remind_updated_at_ms=$v WHERE id=$id",
            ("$v", liveUpdatedAtMillis),
            ("$id", item.Id));

        await writer.DeleteAsync(item.Id);

        var delete = (await database.GetOutboxAsync()).Single(row => row.Event == "delete");
        using var payload = JsonDocument.Parse(delete.Payload);
        var produced = payload.RootElement.GetProperty("deleted_at_ms").GetInt64();
        Assert.IsTrue(produced > liveUpdatedAtMillis, "tombstone 必须严格大于 live updated_at_ms。");
        Assert.AreEqual("sj-clock-delete", delete.ItemId);
        Assert.AreEqual("WORK_TASK", payload.RootElement.GetProperty("last_known_type").GetString());

        // The Android-side tombstone (echoed from the fixture) converges the delete ACK.
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        SetUplink(
            remote,
            "[]",
            capabilities: capabilities,
            tombstones: $$"""[{"id":"sj-clock-delete","deleted_at_ms":{{produced}},"origin":"mobile","last_known_type":"WORK_TASK"}]""");
        var acknowledged = await sync.IngestAsync();

        Assert.AreEqual(1, acknowledged.Acknowledged);
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").Delivered);
    }

    [TestMethod]
    public async Task DeleteAsync_TransactionFailureRollsBackArchiveTombstoneOutboxAndCounterpart()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "rollback delete",
        });
        // Establish the mobile counterpart through a real phone-echo ACK, then inject a failure
        // that fires after the tombstone/archive writes inside the same delete transaction.
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        const string capabilities = """{"canonical_five_types":true,"canonical_six_statuses":true,"field_presence":true,"tombstones":true}""";
        SetUplink(
            remote,
            $$"""[{"id":"{{item.Id}}","item_type":"task","canonical_type":"WORK_TASK","canonical_status":"OPEN","text":"rollback delete"}]""",
            capabilities: capabilities);
        var ack = await sync.IngestAsync();
        Assert.AreEqual(1, ack.Acknowledged);
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_counterparts"));
        await database.ExecuteAsync("""
            CREATE TRIGGER fail_delete_timeline BEFORE INSERT ON timeline
            WHEN NEW.action='delete' BEGIN SELECT RAISE(ABORT, 'injected delete failure'); END
            """);

        var failure = await Assert.ThrowsExceptionAsync<SqliteException>(() => writer.DeleteAsync(item.Id));
        StringAssert.Contains(failure.Message, "injected delete failure");

        Assert.AreEqual(1L, await database.GetCountAsync("items"), "记录必须保留。");
        Assert.AreEqual(
            "0",
            await ScalarTextAsync(database.Path, "SELECT archived FROM items WHERE id='" + item.Id + "'"),
            "归档必须随事务回滚。");
        Assert.AreEqual(0L, await database.GetCountAsync("mobile_tombstones"), "mobile tombstone 必须回滚。");
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"), "C2C tombstone 必须回滚。");
        Assert.AreEqual(
            "0",
            await ScalarTextAsync(database.Path, "SELECT COUNT(*) FROM sync_outbox WHERE event='delete'"),
            "delete outbox 必须回滚。");
        Assert.AreEqual(
            1L,
            await database.GetCountAsync("mobile_counterparts"),
            "counterpart 代表既有共享关系，删除失败不得移除它。");
        Assert.AreEqual(
            "0",
            await ScalarTextAsync(
                database.Path,
                "SELECT COUNT(*) FROM replication_ops WHERE tbl='items' AND item_id='" + item.Id + "' AND field='$entity' AND kind='delete'"),
            "C2C entity-delete journal 必须回滚。");
        Assert.AreEqual(
            "OPEN",
            (await OpenQueries(database).GetAllAsync()).Single(value => value.Id == item.Id).CanonicalStatus);
    }

    [TestMethod]
    public async Task SyncScheduler_StartsImmediatelyAndStopsCleanly()
    {
        var service = new CountingSyncService();
        await using var scheduler = new SiteWindows.Core.SiteWindowsCoreFactory()
            .CreateSyncScheduler(service, TimeSpan.FromMinutes(2));

        scheduler.Start();
        await service.FirstSync.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await scheduler.StopAsync();

        Assert.IsFalse(scheduler.IsRunning);
        Assert.AreEqual(1, service.SyncCount);
    }

    [TestMethod]
    public async Task SyncScheduler_RetriesAfterUnexpectedFailuresAndExposesSafeStatus()
    {
        var service = new AlwaysFailingSyncService();
        await using var scheduler = new SiteWindows.Core.SiteWindowsCoreFactory()
            .CreateSyncScheduler(service, TimeSpan.FromMilliseconds(10));

        scheduler.Start();
        await service.SecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsTrue(scheduler.IsRunning);
        Assert.AreEqual("同步轮次失败（InvalidOperationException）。", scheduler.LastFailure);
        Assert.IsNotNull(scheduler.LastFailureAt);

        await scheduler.StopAsync();
    }

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static ISyncService CreateSync(TemporaryV11Database database, FakeRemoteStore remote) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

    private static void SetUplink(
        FakeRemoteStore remote,
        string items,
        string recentClosed = "[]",
        string generatedAt = "2026-08-08T10:00:00+08:00",
        string? capabilities = null,
        string? tombstones = null) =>
        remote.SetText(
            "/工地记录/待办/上行.json",
            "{\"schema_version\":\"1.0\",\"generated_at\":\"" + generatedAt
            + "\""
            + (string.IsNullOrWhiteSpace(capabilities) ? "" : ",\"capabilities\":" + capabilities)
            + ",\"items\":" + items + ",\"recent_closed\":" + recentClosed
            + (tombstones is null ? "" : ",\"tombstones\":" + tombstones)
            + "}");

    private static string ReadGoldenDeleteFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "delete-v1.1.json"));

    private static string ReadAndroidLocalPromotionUplinkFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "android-local-promotion-uplink-v1.1.json"));

    private static string ReadAndroidMarkdownGoldenFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "android-markdown-v1.1.md"));

    private static string ReadAndroidMarkdownCompletedGoldenFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "android-markdown-completed-v1.1.md"));

    private static string ReadUpdateDeleteGoldenFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "update-delete-v1.1.json"));

    private static void SetPhoneStatus(FakeRemoteStore remote, string phoneId, string phoneStatus) =>
        SetUplink(
            remote,
            $$"""
            [{"id":"{{phoneId}}","item_type":"WORK_TASK","text":"CR011 边沿测试","status":"{{phoneStatus}}"}]
            """);

    private static Task<SiteItem> CreatePhoneLinkedTaskAsync(
        TemporaryV11Database database,
        string phoneId) =>
        OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "CR011 边沿测试",
            Status = "跟进中",
            OriginRef = phoneId,
        });

    private static async Task<ItemSyncState> ReadItemSyncStateAsync(
        TemporaryV11Database database,
        string itemId)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT status, canonical_status, sj_last_status, updated_at, sync_rev, result, closed_at, closed_by,
                   status_updated_at_ms
            FROM items
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", itemId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync(), $"事项 {itemId} 不存在。");
        return new ItemSyncState(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt64(8));
    }

    private static void AssertExportedEventsMatchRows(JsonElement bundle, IReadOnlyList<TemporaryV11Database.OutboxRow> rows)
    {
        var exported = bundle.GetProperty("events").EnumerateArray().ToArray();
        Assert.AreEqual(rows.Count, exported.Length);
        foreach (var row in rows)
        {
            var eventValue = exported.Single(value => value.GetProperty("event").GetString() == row.Event
                && value.GetProperty("item_id").GetString() == row.ItemId);
            using var expectedPayload = JsonDocument.Parse(row.Payload);
            Assert.AreEqual(
                JsonSerializer.Serialize(expectedPayload.RootElement),
                JsonSerializer.Serialize(eventValue.GetProperty("payload")));
        }
    }

    private sealed class CountingSyncService : ISyncService
    {
        public TaskCompletionSource<bool> FirstSync { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SyncCount { get; private set; }

        public Task<IngestResult> IngestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new IngestResult());

        public Task<ExportResult> ExportAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExportResult());

        public Task<SyncOnceResult> SyncOnceAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyncCount++;
            FirstSync.TrySetResult(true);
            return Task.FromResult(new SyncOnceResult(new IngestResult(), new ExportResult()));
        }
    }

    private sealed record ItemSyncState(
        string Status,
        string CanonicalStatus,
        string SjLastStatus,
        string UpdatedAt,
        long SyncRev,
        string Result,
        string ClosedAt,
        string ClosedBy,
        long StatusUpdatedAtMillis);

    private sealed class AlwaysFailingSyncService : ISyncService
    {
        private int _syncCount;

        public TaskCompletionSource<bool> SecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IngestResult> IngestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new IngestResult());

        public Task<ExportResult> ExportAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExportResult());

        public Task<SyncOnceResult> SyncOnceAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _syncCount) >= 2)
            {
                SecondAttempt.TrySetResult(true);
            }

            throw new InvalidOperationException("simulated failure");
        }
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
