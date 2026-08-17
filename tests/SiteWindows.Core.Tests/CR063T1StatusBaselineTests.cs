using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// HTML is only a display artifact.  The status conflict baseline is established solely by an
/// actual uplink observation, so a successful snapshot upload can never turn stale phone data
/// into an apparent user edit.
/// </summary>
[TestClass]
public sealed class CR063T1StatusBaselineTests
{
    [TestMethod]
    public async Task Export_DoesNotTreatHtmlSnapshotAsPhoneStatusObservation()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "pc item",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        var exported = await sync.ExportAsync();

        Assert.IsTrue(exported.MobileSnapshotPutSucceeded);
        Assert.AreEqual("", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("OPEN", state.CanonicalStatus,
            "The first actual phone observation establishes a baseline; it does not overwrite a PC state.");
        Assert.AreEqual("FOLLOW_UP", state.SjLastStatus);
    }

    [TestMethod]
    public async Task ActualPhoneStateChange_AfterItsOwnBaseline_IsAppliedAndARepeatIsNoOp()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "pc item",
        });
        var remote = new FakeRemoteStore();
        var sync = CreateSync(database, remote);

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();
        await writer.PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "\u8ddf\u8fdb\u4e2d",
        }));

        SetPhoneStatus(remote, item.Id, "OPEN");
        await sync.IngestAsync();
        var accepted = await ReadItemSyncStateAsync(database, item.Id);
        await sync.IngestAsync();
        var repeated = await ReadItemSyncStateAsync(database, item.Id);

        Assert.AreEqual("OPEN", accepted.CanonicalStatus);
        Assert.AreEqual("OPEN", accepted.SjLastStatus);
        Assert.AreEqual(accepted.UpdatedAt, repeated.UpdatedAt);
        Assert.AreEqual(accepted.SyncRev, repeated.SyncRev);
    }

    [TestMethod]
    public async Task SnapshotUploadFailure_UsesTheSameActualUplinkOnlyBaselineRule()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "pc item",
        });
        var remote = new FakeRemoteStore { FailNextPutContainingPath = ".html" };
        var sync = CreateSync(database, remote);

        var exported = await sync.ExportAsync();

        Assert.IsTrue(exported.DownlinkPutSucceeded);
        Assert.IsFalse(exported.MobileSnapshotPutSucceeded);
        Assert.AreEqual("", (await ReadItemSyncStateAsync(database, item.Id)).SjLastStatus);

        SetPhoneStatus(remote, item.Id, "FOLLOW_UP");
        await sync.IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        Assert.AreEqual("OPEN", state.CanonicalStatus);
        Assert.AreEqual("FOLLOW_UP", state.SjLastStatus);
    }

    [TestMethod]
    public async Task TerminalPhoneClosure_IsNotBlockedByTheInitialObservationGate()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "pc item",
        });
        var remote = new FakeRemoteStore();
        SetPhoneStatus(remote, item.Id, "CANCELLED");

        await CreateSync(database, remote).IngestAsync();

        var state = await ReadItemSyncStateAsync(database, item.Id);
        // CR-099：退役的 CANCELLED 归一为 DONE 入库；上报的原始字面量仍原样留在 sj_last_status，
        // 这一列是"手机端说了什么"的观测记录，不是词表。
        Assert.AreEqual("DONE", state.CanonicalStatus);
        Assert.AreEqual("CANCELLED", state.SjLastStatus);
        Assert.AreEqual("sj", state.ClosedBy);
        Assert.IsFalse(string.IsNullOrWhiteSpace(state.ClosedAt));
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static ISyncService CreateSync(TemporaryV11Database database, FakeRemoteStore remote) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

    private static void SetPhoneStatus(FakeRemoteStore remote, string phoneId, string phoneStatus) =>
        remote.SetText(
            "/\u5de5\u5730\u8bb0\u5f55/\u5f85\u529e/\u4e0a\u884c.json",
            $$"""
            {"schema_version":"1.0","generated_at":"2026-08-12T10:00:00+08:00",
             "items":[{"id":"{{phoneId}}","item_type":"WORK_TASK","text":"phone item","status":"{{phoneStatus}}"}],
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
            SELECT status, canonical_status, sj_last_status, updated_at, sync_rev, result, closed_at, closed_by
            FROM items
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", itemId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync(), $"Item {itemId} was not found.");
        return new ItemSyncState(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7));
    }

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private sealed record ItemSyncState(
        string Status,
        string CanonicalStatus,
        string SjLastStatus,
        string UpdatedAt,
        long SyncRev,
        string Result,
        string ClosedAt,
        string ClosedBy);
}
