using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressNodeWriterTests
{
    [TestMethod]
    public async Task UpdateNodeAsync_SetsLockedAndWritesEditLog()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        var node = await writer.UpdateNodeAsync("node-1", new ProgressNodePatch
        {
            LatestProgress = "50%",
            Status = "进行中",
        });

        Assert.AreEqual("进行中", node.Status);
        Assert.AreEqual("50%", node.LatestProgress);
        Assert.AreEqual(1, node.Locked);
        Assert.AreEqual("pc", node.LockedBy);
        Assert.IsFalse(string.IsNullOrWhiteSpace(node.LockedAt));
        var editLogs = await database.GetEditLogsAsync();
        Assert.IsTrue(editLogs.Any(r => r.Table == "progress_nodes" && r.Field == "locked" && r.NewValue == "1"));
    }

    [TestMethod]
    public async Task SetLockedAsync_TogglesLock()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        var locked = await writer.SetLockedAsync("node-1", true);
        Assert.AreEqual(1, locked.Locked);

        var unlocked = await writer.SetLockedAsync("node-1", false);
        Assert.AreEqual(0, unlocked.Locked);
        Assert.AreEqual("", unlocked.LockedAt);
    }

    [TestMethod]
    public async Task AddLocalNodeAsync_IsLockedByDefault()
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
        Assert.AreEqual(1, node.Locked);
        Assert.AreEqual("pc", node.LockedBy);
        Assert.AreEqual(1L, await database.GetCountAsync("progress_nodes"));
    }

    [TestMethod]
    public async Task DeleteNodeAsync_WritesTombstone()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        await writer.DeleteNodeAsync("node-1");

        Assert.AreEqual(0L, await database.GetCountAsync("progress_nodes"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
    }

    private static IProgressNodeWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseWithNodeAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('node-1', '1', '原节点', '2026-08-08T08:00:00+08:00')
            """);
        return database;
    }
}
