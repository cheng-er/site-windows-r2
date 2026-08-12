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
        Assert.AreEqual("未处理", state.SjLastStatus);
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
        Assert.AreEqual("跟进中", state.SjLastStatus);
        Assert.AreEqual(statusAuditCountBeforeRepeat, statusAuditCountAfterRepeat);
    }

    [TestMethod]
    public async Task Uplink_PhoneActuallyChanged_IsApplied()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        const string phoneId = "sj-cr011-edge";
        var item = await CreatePhoneLinkedTaskAsync(database, phoneId);
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        SetPhoneStatus(remote, phoneId, "FOLLOW_UP");
        await sync.IngestAsync();
        SetPhoneStatus(remote, phoneId, "OPEN");

        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var logs = await database.GetEditLogsAsync();
        Assert.AreEqual("未处理", state.Status);
        Assert.AreEqual("未处理", state.SjLastStatus);
        Assert.AreEqual(
            1,
            logs.Count(log => log.Source == "win-ingest" && log.ItemId == item.Id && log.Field == "status"));
        var auditBatch = await ScalarTextAsync(database.Path,
            "SELECT batch_id FROM edit_log WHERE source='win-ingest' AND item_id='" + item.Id + "' AND field='status' ORDER BY id DESC LIMIT 1");
        var replicationBatch = await ScalarTextAsync(database.Path,
            "SELECT batch_id FROM replication_ops WHERE tbl='items' AND item_id='" + item.Id + "' AND field='status' ORDER BY relay_seq DESC LIMIT 1");
        Assert.IsFalse(string.IsNullOrWhiteSpace(auditBatch));
        Assert.AreEqual(replicationBatch, auditBatch, "SyncService 审计与 collector 写入必须共用 batch_id。");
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
        Assert.AreEqual("跟进中", repeated.SjLastStatus);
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
        Assert.AreEqual("跟进中", state.SjLastStatus);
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
        Assert.AreEqual("未处理", updated.Status);
        Assert.AreEqual("", updated.SjLastStatus);
    }

    [TestMethod]
    public async Task Uplink_NoteType_Untouched()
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
        Assert.AreEqual(0, result.FailedItems);
        Assert.AreEqual("", state.Status);
        Assert.AreEqual("", state.SjLastStatus);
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
    public async Task IngestAsync_ArbitratesDueAcrossAllCr004Variants()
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

        Assert.AreEqual(2, result.Updated);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", items["sj-empty"].DueAt);
        Assert.AreEqual("2026-08-08T09:00:00+08:00", items["sj-empty"].DueUpdatedAt);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", items["sj-same"].DueAt);
        Assert.AreEqual("2026-08-08T09:00:00+08:00", items["sj-same"].DueUpdatedAt);
        Assert.AreEqual("2026-08-11T09:00:00+08:00", items["sj-missing"].DueAt);
        Assert.AreEqual("2026-08-11T12:00:00+08:00", items["sj-missing"].DueUpdatedAt);
        Assert.AreEqual("2026-08-12T09:00:00+08:00", items["sj-stamped"].DueAt);
        Assert.AreEqual("2026-08-12T09:00:00+08:00", items["sj-stamped"].DueUpdatedAt);
        var missingTimeline = await OpenQueries(database).GetTimelineAsync("sj-missing");
        StringAssert.Contains(missingTimeline[^1].Content, "戳缺失，按快照时间");
    }

    [TestMethod]
    public async Task IngestAsync_ArbitratesRemindWithTheSameFallbackRule()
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
        var timeline = await OpenQueries(database).GetTimelineAsync(item.Id);

        Assert.AreEqual("2026-08-11T08:00:00+08:00", item.RemindAt);
        Assert.AreEqual("2026-08-11T10:00:00+08:00", item.RemindUpdatedAt);
        StringAssert.Contains(timeline[^1].Content, "戳缺失，按快照时间");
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
    public async Task IngestAsync_MapsCr005TypesAndProtectsComputerCompletionFields()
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

        Assert.AreEqual(4, result.Inserted);
        Assert.AreEqual("issue", items["sj-issue"].ItemType);
        Assert.AreEqual("未处理", items["sj-issue"].Status);
        Assert.AreEqual("note", items["sj-fact"].ItemType);
        Assert.AreEqual("task", items["sj-task"].ItemType);
        Assert.AreEqual("跟进中", items["sj-task"].Status);
        Assert.AreEqual("note", items["sj-note"].ItemType);
        Assert.IsFalse(items.ContainsKey("sj-reminder"));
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
              {"id":"sj-good","item_type":"WORK_TASK","text":"正常","photos":["原图/a.jpg"],"status":"OPEN"}
            ]
            """);

        var result = await CreateSync(database, remote).IngestAsync();
        var items = await OpenQueries(database).GetAllAsync();

        Assert.AreEqual(2, result.FailedItems);
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("原图/a.jpg", JsonDocument.Parse(items[0].Photos).RootElement[0].GetString());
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
        var closed = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "已闭环",
            ["result"] = "手机已消费",
        }));
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "升级来源" });
        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-13T10:00:00+08:00",
        });
        var expected = await database.GetOutboxAsync();
        CollectionAssert.AreEquivalent(
            new[] { "create", "due", "remind", "close", "promote" },
            expected.Select(row => row.Event).Distinct().ToArray());

        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        var firstExport = await sync.ExportAsync();
        var secondExport = await sync.ExportAsync();
        var downlinks = remote.Puts.Where(put => put.Path.EndsWith("/下行.json", StringComparison.Ordinal)).ToArray();
        using var firstBundle = JsonDocument.Parse(downlinks[0].Content);
        using var secondBundle = JsonDocument.Parse(downlinks[1].Content);

        Assert.IsTrue(firstExport.DownlinkPutSucceeded);
        Assert.IsTrue(secondExport.DownlinkPutSucceeded);
        Assert.AreEqual(5, firstExport.EventsPackaged);
        Assert.AreEqual(5, secondExport.EventsPackaged);
        Assert.AreEqual(2, downlinks.Length);
        Assert.AreEqual(5, firstBundle.RootElement.GetProperty("events").GetArrayLength());
        Assert.IsTrue((await database.GetOutboxAsync()).All(row => row.Delivered == 0));
        AssertExportedEventsMatchRows(firstBundle.RootElement, expected);
        AssertExportedEventsMatchRows(secondBundle.RootElement, expected);

        SetUplink(
            remote,
            $$"""
            [
              {"id":"sj-task","item_type":"WORK_TASK","text":"同步任务","status":"DONE","due_at":"{{due.DueAt}}","due_updated_at":"{{due.DueUpdatedAt}}","remind_at":"{{remind.RemindAt}}","remind_updated_at":"{{remind.RemindUpdatedAt}}"},
              {"id":"{{promotion.Task.Id}}","item_type":"WORK_TASK","text":"升级来源","status":"OPEN"}
            ]
            """,
            $$"""
            [{"id":"sj-task","closed_at":"{{closed.ClosedAt}}","result":"手机已消费"}]
            """);

        var firstIngest = await sync.IngestAsync();
        var partiallyAcknowledged = await database.GetOutboxAsync();

        Assert.AreEqual(4, firstIngest.Acknowledged);
        Assert.AreEqual(
            0,
            partiallyAcknowledged.Single(row => row.Event == "create").Delivered,
            "上行中的 sj-task 不能确认本机 pc-* 创建事件。");
        Assert.IsTrue(partiallyAcknowledged.Where(row => row.Event != "create").All(row => row.Delivered == 1));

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
            5,
            (await database.GetEditLogsAsync()).Count(log => log.Source == "win-sync" && log.Field == "delivered" && log.NewValue == "1"));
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
        Assert.AreEqual("pc-pending", rows.Single().ItemId);
        Assert.AreEqual(0, rows.Single().Delivered);
        Assert.IsTrue((await database.GetEditLogsAsync()).Any(log => log.Table == "sync_outbox" && log.Operation == "delete"));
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
        await writer.PatchAsync(closed.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "已闭环",
            ["result"] = "完成",
        }));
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
        string generatedAt = "2026-08-08T10:00:00+08:00") =>
        remote.SetText(
            "/工地记录/待办/上行.json",
            "{\"schema_version\":\"1.0\",\"generated_at\":\"" + generatedAt
            + "\",\"items\":" + items + ",\"recent_closed\":" + recentClosed + "}");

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
            SELECT status, sj_last_status, updated_at, sync_rev, result, closed_at, closed_by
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
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6));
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
        string SjLastStatus,
        string UpdatedAt,
        long SyncRev,
        string Result,
        string ClosedAt,
        string ClosedBy);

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
