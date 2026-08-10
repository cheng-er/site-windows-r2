using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SchemaMigrationTests
{
    [TestMethod]
    public async Task Migrate_AddsSjLastStatusColumn()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await migrator.MigrateAsync();

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(items)";
        await using var reader = await command.ExecuteReaderAsync();
        var found = false;
        while (await reader.ReadAsync())
        {
            if (!string.Equals(reader.GetString(1), "sj_last_status", StringComparison.Ordinal)) continue;
            found = true;
            Assert.AreEqual("TEXT", reader.GetString(2));
            Assert.AreEqual(1L, reader.GetInt64(3));
            Assert.AreEqual("''", reader.GetString(4));
        }

        Assert.IsTrue(found, "迁移后 items 必须包含 sj_last_status。");
    }

    [TestMethod]
    public async Task Migrate_IsIdempotentForSjLastStatus()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();
        var columns = await database.GetColumnsAsync("items");

        Assert.AreEqual(8, first.AppliedChangeCount);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.AreEqual(1, columns.Count(column => column == "sj_last_status"));
    }

    [TestMethod]
    public async Task Migrate_DoesNotBackfillSjLastStatus()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('pc-before-2', 'task', '旧事项二', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00')");
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('pc-before-3', 'task', '旧事项三', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00')");

        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM items WHERE sj_last_status=''";
        Assert.AreEqual(3L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    [TestMethod]
    public async Task MigrateAsync_FromV11_AddsV12ColumnsRecurrencesV13NextStepsAndV14ReminderLedger()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        var itemColumns = await database.GetColumnsAsync("items");
        var recurrenceColumns = await database.GetColumnsAsync("recurrences");
        var reminderFiredColumns = await database.GetColumnsAsync("reminder_fired");

        CollectionAssert.Contains(itemColumns.ToList(), "remind_at");
        CollectionAssert.Contains(itemColumns.ToList(), "remind_updated_at");
        CollectionAssert.Contains(itemColumns.ToList(), "next_steps");
        CollectionAssert.AreEquivalent(
            new[] { "id", "enabled", "template", "rule", "lead_days", "next_due", "created_at" },
            recurrenceColumns.ToList());
        CollectionAssert.AreEquivalent(
            new[] { "id", "item_id", "kind", "at", "fired_at" },
            reminderFiredColumns.ToList());
        var tombstonesColumns = await database.GetColumnsAsync("tombstones");
        CollectionAssert.AreEquivalent(
            new[] { "id", "tbl", "deleted_at", "by_device" },
            tombstonesColumns.ToList());
        var progressNodeColumns = await database.GetColumnsAsync("progress_nodes");
        CollectionAssert.Contains(progressNodeColumns.ToList(), "locked");
        CollectionAssert.Contains(progressNodeColumns.ToList(), "locked_at");
        CollectionAssert.Contains(progressNodeColumns.ToList(), "locked_by");
        Assert.AreEqual("1.4", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.IsTrue(result.RemindAtAdded);
        Assert.IsTrue(result.RemindUpdatedAtAdded);
        Assert.IsTrue(result.RecurrencesTableCreated);
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.AreEqual(8, result.AppliedChangeCount);
    }

    [TestMethod]
    public async Task MigrateAsync_FromV12_AddsV13NextStepsAndV14ReminderLedger()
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
        Assert.AreEqual("1.4", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.IsFalse(result.RemindAtAdded);
        Assert.IsFalse(result.RemindUpdatedAtAdded);
        Assert.IsFalse(result.RecurrencesTableCreated);
        Assert.AreEqual(5, result.AppliedChangeCount);
    }

    [TestMethod]
    public async Task MigrateAsync_FromV13_AddsOnlyReminderLedgerAndIsIdempotent()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync("ALTER TABLE items ADD COLUMN remind_at TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync("ALTER TABLE items ADD COLUMN remind_updated_at TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE TABLE recurrences (id TEXT PRIMARY KEY, enabled INTEGER NOT NULL DEFAULT 1, template TEXT NOT NULL, rule TEXT NOT NULL, lead_days INTEGER NOT NULL DEFAULT 0, next_due TEXT NOT NULL, created_at TEXT NOT NULL)");
        await database.ExecuteAsync("ALTER TABLE items ADD COLUMN next_steps TEXT NOT NULL DEFAULT '[]'");
        await database.ExecuteAsync("UPDATE meta SET v='1.3' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var reminderLedgerCount = await database.GetCountAsync("reminder_fired");
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("1.4", first.SchemaVersion);
        Assert.IsTrue(first.ReminderFiredTableCreated);
        Assert.IsTrue(first.TombstonesTableCreated);
        Assert.IsTrue(first.ProgressNodesLockedAdded);
        Assert.AreEqual(4, first.AppliedChangeCount);
        Assert.AreEqual("1.4", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(0L, reminderLedgerCount);
        Assert.IsFalse(second.ReminderFiredTableCreated);
        Assert.IsFalse(second.TombstonesTableCreated);
        Assert.IsFalse(second.ProgressNodesLockedAdded);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.AreEqual(reminderLedgerCount, await database.GetCountAsync("reminder_fired"));
    }

    [TestMethod]
    public async Task MigrateAsync_ConcurrentCallsShareTheWriteGateAndBothSucceed()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var results = await Task.WhenAll(migrator.MigrateAsync(), migrator.MigrateAsync());

        Assert.AreEqual("1.4", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(8, results.Sum(result => result.AppliedChangeCount));
        Assert.AreEqual(1, results.Count(result => result.ReminderFiredTableCreated));
        Assert.AreEqual(1, results.Count(result => result.TombstonesTableCreated));
        Assert.AreEqual(1, results.Count(result => result.ProgressNodesLockedAdded));
        Assert.AreEqual(0L, await database.GetCountAsync("reminder_fired"));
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
        Assert.IsFalse(secondResult.ReminderFiredTableCreated);
        Assert.IsFalse(secondResult.TombstonesTableCreated);
        Assert.IsFalse(secondResult.ProgressNodesLockedAdded);
        Assert.IsFalse(secondResult.SchemaVersionUpdated);
        Assert.AreEqual(itemCountAfterFirstRun, await database.GetCountAsync("items"));
        Assert.AreEqual(itemColumnCountAfterFirstRun, (await database.GetColumnsAsync("items")).Count);
        Assert.AreEqual(recurrenceColumnCountAfterFirstRun, (await database.GetColumnsAsync("recurrences")).Count);
        Assert.AreEqual(metaCountAfterFirstRun, await database.GetCountAsync("meta"));
        Assert.AreEqual("wal", await database.GetJournalModeAsync());
    }
}
