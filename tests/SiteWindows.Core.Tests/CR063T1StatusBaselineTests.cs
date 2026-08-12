using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// CR-063 T1（C1）option 3：导出成功后按手机快照播种空基线。
/// 设计方批注 §3 的 7 项回归测试，全部走真实服务（SqliteSyncService）+ 真实迁移库。
/// </summary>
[TestClass]
public sealed class CR063T1StatusBaselineTests
{
    [TestMethod]
    public async Task Export_SeedsEmptyBaselineFromSnapshot_ThenFirstPhoneChangeIsAccepted()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        Assert.AreEqual("", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        var exported = await sync.ExportAsync();

        Assert.IsTrue(exported.MobileSnapshotPutSucceeded);
        Assert.AreEqual("未处理", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var timeline = await OpenQueries(database).GetTimelineAsync(item.Id);
        var logs = await database.GetEditLogsAsync();
        Assert.AreEqual("跟进中", state.Status);
        Assert.AreEqual("跟进中", state.SjLastStatus);
        Assert.AreEqual(1, timeline.Count(entry => entry.Action == "status"));
        Assert.AreEqual(1, logs.Count(log => log.Source == "win-ingest" && log.ItemId == item.Id && log.Field == "status"));
    }

    [TestMethod]
    public async Task Export_SecondRoundRepeatingSeededStatus_DoesNotRewrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        await sync.ExportAsync();
        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();
        var accepted = await ReadItemSyncStateAsync(database, item.Id);
        var timelineAfterFirst = (await OpenQueries(database).GetTimelineAsync(item.Id))
            .Count(entry => entry.Action == "status");

        await sync.IngestAsync();

        var repeated = await ReadItemSyncStateAsync(database, item.Id);
        var timelineAfterRepeat = (await OpenQueries(database).GetTimelineAsync(item.Id))
            .Count(entry => entry.Action == "status");
        Assert.AreEqual("跟进中", repeated.Status);
        Assert.AreEqual(accepted.UpdatedAt, repeated.UpdatedAt);
        Assert.AreEqual(accepted.SyncRev, repeated.SyncRev);
        Assert.AreEqual(timelineAfterFirst, timelineAfterRepeat);
    }

    [TestMethod]
    public async Task DailyReportCreatedItem_ExportSeedsBaseline_ThenPhoneChangeAccepted()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        remote.SetText(
            "/工地记录/2026-08-12/2026-08-12.md",
            "## 现场记录\n### 工作事项\n日报创建的事项\n");
        var sync = CreateSync(database, remote);

        await sync.IngestAsync();

        var item = (await OpenQueries(database).GetAllAsync()).Single();
        Assert.AreEqual("", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        await sync.ExportAsync();

        Assert.AreEqual(item.Status, (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var timeline = await OpenQueries(database).GetTimelineAsync(item.Id);
        Assert.AreEqual("跟进中", state.Status);
        Assert.AreEqual(1, timeline.Count(entry => entry.Action == "status"));
    }

    [TestMethod]
    public async Task PcEditAfterSeeding_SurvivesPhoneRepeatedReportOfOldStatus()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        await sync.ExportAsync();
        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();
        Assert.AreEqual("跟进中", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        await OpenWriter(database).PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "未处理",
        }));
        await sync.ExportAsync();
        var baselineAfterReExport = (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus;
        Assert.AreEqual("跟进中", baselineAfterReExport, "非空基线不得被再次导出覆盖。");

        var timelineBeforeRepeat = (await OpenQueries(database).GetTimelineAsync(item.Id))
            .Count(entry => entry.Action == "status");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var timelineAfterRepeat = (await OpenQueries(database).GetTimelineAsync(item.Id))
            .Count(entry => entry.Action == "status");
        Assert.AreEqual("未处理", state.Status, "手机重复上报未改过的旧状态不得覆盖 PC 更新。");
        Assert.AreEqual(timelineBeforeRepeat, timelineAfterRepeat);
    }

    [TestMethod]
    public async Task TerminalClosure_AfterSeeding_StillWorks()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);
        await sync.ExportAsync();
        SetPhoneStatus(remote, item.Id, "DONE");

        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("已闭环", state.Status);
        Assert.AreEqual("手机端已闭环（未填写说明）", state.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(state.ClosedAt));
        Assert.AreEqual("sj", state.ClosedBy);
    }

    [TestMethod]
    public async Task SnapshotUploadFailure_KeepsBaselineEmpty_AndNextPhoneReportStillRejected()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var remote = new FakeRemoteStore { FailNextPutContainingPath = "手机快照.html" };
        var sync = CreateSync(database, remote);

        var exported = await sync.ExportAsync();

        Assert.IsTrue(exported.DownlinkPutSucceeded);
        Assert.IsFalse(exported.MobileSnapshotPutSucceeded);
        Assert.AreEqual("", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus,
            "快照上传失败时手机从未看到该条目，基线必须保持为空。");

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var timeline = await OpenQueries(database).GetTimelineAsync(item.Id);
        var logs = await database.GetEditLogsAsync();
        Assert.AreEqual("未处理", state.Status, "手机从未看到该条目，首报仍应被拒绝（不落地）。");
        Assert.AreEqual(0, timeline.Count(entry => entry.Action == "status"));
        Assert.AreEqual(0, logs.Count(log => log.Source == "win-ingest" && log.ItemId == item.Id && log.Field == "status"));
    }

    [TestMethod]
    public async Task Seeding_IsIdempotent_AndNeverOverwritesNonEmptyBaseline_AndSkipsNotes()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑创建的事项",
        });
        var note = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            Text = "随手记不受播种影响",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        await sync.ExportAsync();
        await sync.ExportAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        var noteState = await ReadItemSyncStateAsync(database, note.Id);
        Assert.AreEqual("未处理", state.SjLastStatus, "两次导出后播种结果不变（幂等）。");
        Assert.AreEqual("", noteState.SjLastStatus, "note 类型不得被播种。");

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();
        await OpenWriter(database).PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "未处理",
        }));
        await sync.ExportAsync();

        Assert.AreEqual(
            "跟进中",
            (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus,
            "非空基线绝不被快照覆盖。");

        await database.ExecuteAsync(
            "UPDATE items SET sj_last_status='手机态' WHERE id=$id",
            ("$id", item.Id));
        await sync.ExportAsync();

        Assert.AreEqual(
            "手机态",
            (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus,
            "非空基线绝不被快照覆盖（任意来源）。");
    }

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static ISyncService CreateSync(TemporaryV11Database database, FakeRemoteStore remote) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

    private static void SetPhoneStatus(FakeRemoteStore remote, string phoneId, string phoneStatus) =>
        remote.SetText(
            "/工地记录/待办/上行.json",
            $$"""
            {"schema_version":"1.0","generated_at":"2026-08-12T10:00:00+08:00",
             "items":[{"id":"{{phoneId}}","item_type":"WORK_TASK","text":"手机侧原文","status":"{{phoneStatus}}"}],
             "recent_closed":[]}
            """);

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

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private sealed record ItemSyncState(
        string Status,
        string SjLastStatus,
        string UpdatedAt,
        long SyncRev,
        string Result,
        string ClosedAt,
        string ClosedBy);
}
