using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SchemaMigrationTests
{
    [TestMethod]
    public async Task MigrateAsync_FromV11_AddsV12ColumnsRecurrencesAndV13NextSteps()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        var itemColumns = await database.GetColumnsAsync("items");
        var recurrenceColumns = await database.GetColumnsAsync("recurrences");

        CollectionAssert.Contains(itemColumns.ToList(), "remind_at");
        CollectionAssert.Contains(itemColumns.ToList(), "remind_updated_at");
        CollectionAssert.Contains(itemColumns.ToList(), "next_steps");
        CollectionAssert.AreEquivalent(
            new[] { "id", "enabled", "template", "rule", "lead_days", "next_due", "created_at" },
            recurrenceColumns.ToList());
        Assert.AreEqual("1.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.IsTrue(result.RemindAtAdded);
        Assert.IsTrue(result.RemindUpdatedAtAdded);
        Assert.IsTrue(result.RecurrencesTableCreated);
        Assert.IsTrue(result.NextStepsAdded);
        Assert.AreEqual(4, result.AppliedChangeCount);
    }

    [TestMethod]
    public async Task MigrateAsync_FromV12_AddsOnlyTheV13NextStepsColumn()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync("ALTER TABLE items ADD COLUMN remind_at TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync("ALTER TABLE items ADD COLUMN remind_updated_at TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE TABLE recurrences (id TEXT PRIMARY KEY, enabled INTEGER NOT NULL DEFAULT 1, template TEXT NOT NULL, rule TEXT NOT NULL, lead_days INTEGER NOT NULL DEFAULT 0, next_due TEXT NOT NULL, created_at TEXT NOT NULL)");
        await database.ExecuteAsync("UPDATE meta SET v='1.2' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        CollectionAssert.Contains((await database.GetColumnsAsync("items")).ToList(), "next_steps");
        Assert.AreEqual("1.3", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsFalse(result.RemindAtAdded);
        Assert.IsFalse(result.RemindUpdatedAtAdded);
        Assert.IsFalse(result.RecurrencesTableCreated);
        Assert.AreEqual(1, result.AppliedChangeCount);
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
        Assert.IsFalse(secondResult.NextStepsAdded);
        Assert.IsFalse(secondResult.SchemaVersionUpdated);
        Assert.AreEqual(itemCountAfterFirstRun, await database.GetCountAsync("items"));
        Assert.AreEqual(itemColumnCountAfterFirstRun, (await database.GetColumnsAsync("items")).Count);
        Assert.AreEqual(recurrenceColumnCountAfterFirstRun, (await database.GetColumnsAsync("recurrences")).Count);
        Assert.AreEqual(metaCountAfterFirstRun, await database.GetCountAsync("meta"));
        Assert.AreEqual("wal", await database.GetJournalModeAsync());
    }
}
