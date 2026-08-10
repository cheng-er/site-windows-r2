using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressNodeWriterTests
{
    [TestMethod]
    public async Task UpdateNodeAsync_LeavesLegacyLockColumnsUntouchedAndAuditsEachChange()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        await database.ExecuteAsync(
            "UPDATE progress_nodes SET locked=1, locked_at='2026-08-08T08:00:00+08:00', locked_by='legacy' WHERE id='node-1'");
        var writer = OpenWriter(database);

        var node = await writer.UpdateNodeAsync("node-1", new ProgressNodePatch
        {
            LatestProgress = "50%",
            Status = "进行中",
        });

        Assert.AreEqual("进行中", node.Status);
        Assert.AreEqual("50%", node.LatestProgress);
        Assert.AreEqual(1, node.Locked);
        Assert.AreEqual("legacy", node.LockedBy);
        var editLogs = (await database.GetEditLogsAsync())
            .Where(row => row.Table == "progress_nodes" && row.ItemId == "node-1")
            .ToArray();
        CollectionAssert.AreEquivalent(new[] { "latest_progress", "status" }, editLogs.Select(row => row.Field).ToArray());
        Assert.IsTrue(editLogs.All(row => row.Source == "win" && row.Operation == "update"));
    }

    [TestMethod]
    public async Task AddLocalNodeAsync_UsesDeadColumnDefaultsAndWritesCreateAudit()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var writer = OpenWriter(database);

        var node = await writer.AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "node-local",
            Sequence = "2",
            Title = "本地节点",
        });

        Assert.AreEqual("node-local", node.Id);
        Assert.AreEqual(0, node.Locked);
        Assert.AreEqual("", node.LockedAt);
        Assert.AreEqual("", node.LockedBy);
        var audit = (await database.GetEditLogsAsync()).Single(row => row.ItemId == "node-local");
        Assert.AreEqual("win", audit.Source);
        Assert.AreEqual("create", audit.Operation);
    }

    [TestMethod]
    public async Task DeleteNodeAsync_WritesTombstoneAndDeleteAudit()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        await writer.DeleteNodeAsync("node-1");

        Assert.AreEqual(0L, await database.GetCountAsync("progress_nodes"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        var deviceId = await database.GetMetaAsync("device_id");
        Assert.IsTrue(deviceId.StartsWith("pc-", StringComparison.Ordinal), deviceId);
        Assert.AreEqual(deviceId, await ScalarTextAsync(
            database,
            "SELECT by_device FROM tombstones WHERE id='node-1' AND tbl='progress_nodes'"));
        Assert.AreNotEqual("pc", deviceId);
        var audit = (await database.GetEditLogsAsync()).Single(row => row.ItemId == "node-1");
        Assert.AreEqual("win", audit.Source);
        Assert.AreEqual("delete", audit.Operation);
    }

    [TestMethod]
    public async Task SetLockedAsync_CompatibilityMethodIsDisabledWithoutMutation()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        await Assert.ThrowsExceptionAsync<NotSupportedException>(() => writer.SetLockedAsync("node-1", true));

        Assert.AreEqual(1L, await database.GetCountAsync("progress_nodes"));
        Assert.AreEqual(0, (await database.GetEditLogsAsync()).Count);
    }

    private static IProgressNodeWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseWithNodeAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-1', '1', '原节点', '2026-08-08T08:00:00+08:00')");
        return database;
    }

    private static async Task<string> ScalarTextAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }
}
