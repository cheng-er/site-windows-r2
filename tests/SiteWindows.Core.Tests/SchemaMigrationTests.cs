using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SchemaMigrationTests
{
    [TestMethod]
    public async Task MigrateAsync_FromV11_AddsV12ColumnsAndRecurrences()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        var itemColumns = await database.GetColumnsAsync("items");
        var recurrenceColumns = await database.GetColumnsAsync("recurrences");

        CollectionAssert.Contains(itemColumns.ToList(), "remind_at");
        CollectionAssert.Contains(itemColumns.ToList(), "remind_updated_at");
        CollectionAssert.AreEquivalent(
            new[] { "id", "enabled", "template", "rule", "lead_days", "next_due", "created_at" },
            recurrenceColumns.ToList());
        Assert.AreEqual("1.2", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.IsTrue(result.RemindAtAdded);
        Assert.IsTrue(result.RemindUpdatedAtAdded);
        Assert.IsTrue(result.RecurrencesTableCreated);
        Assert.AreEqual(3, result.AppliedChangeCount);
    }

    [TestMethod]
    public async Task MigrateAsync_WhenRunTwice_LeavesCountsAndSchemaUnchanged()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await migrator.MigrateAsync();
        var itemCountAfterFirstRun = await database.GetCountAsync("items");
        var itemColumnCountAfterFirstRun = (await database.GetColumnsAsync("items")).Count;
        var recurrenceColumnCountAfterFirstRun = (await database.GetColumnsAsync("recurrences")).Count;
        var metaCountAfterFirstRun = await database.GetCountAsync("meta");

        var secondResult = await migrator.MigrateAsync();

        Assert.AreEqual(0, secondResult.AppliedChangeCount);
        Assert.IsFalse(secondResult.RemindAtAdded);
        Assert.IsFalse(secondResult.RemindUpdatedAtAdded);
        Assert.IsFalse(secondResult.RecurrencesTableCreated);
        Assert.IsFalse(secondResult.SchemaVersionUpdated);
        Assert.AreEqual(itemCountAfterFirstRun, await database.GetCountAsync("items"));
        Assert.AreEqual(itemColumnCountAfterFirstRun, (await database.GetColumnsAsync("items")).Count);
        Assert.AreEqual(recurrenceColumnCountAfterFirstRun, (await database.GetColumnsAsync("recurrences")).Count);
        Assert.AreEqual(metaCountAfterFirstRun, await database.GetCountAsync("meta"));
        Assert.AreEqual("wal", await database.GetJournalModeAsync());
    }
}
