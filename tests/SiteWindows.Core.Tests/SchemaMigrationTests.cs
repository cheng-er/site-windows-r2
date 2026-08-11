using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SchemaMigrationTests
{
    private const string LegacyTombstonesDdl = """
        CREATE TABLE tombstones (
          id TEXT PRIMARY KEY,
          tbl TEXT NOT NULL,
          deleted_at TEXT NOT NULL,
          by_device TEXT NOT NULL DEFAULT ''
        )
        """;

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

        Assert.AreEqual(13, first.AppliedChangeCount);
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
        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.IsTrue(result.RemindAtAdded);
        Assert.IsTrue(result.RemindUpdatedAtAdded);
        Assert.IsTrue(result.RecurrencesTableCreated);
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.AreEqual(13, result.AppliedChangeCount);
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
        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.IsFalse(result.RemindAtAdded);
        Assert.IsFalse(result.RemindUpdatedAtAdded);
        Assert.IsFalse(result.RecurrencesTableCreated);
        Assert.AreEqual(10, result.AppliedChangeCount);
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

        Assert.AreEqual("1.7", first.SchemaVersion);
        Assert.IsTrue(first.ReminderFiredTableCreated);
        Assert.IsTrue(first.TombstonesTableCreated);
        Assert.IsTrue(first.ProgressNodesLockedAdded);
        Assert.AreEqual(9, first.AppliedChangeCount);
        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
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

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(13, results.Sum(result => result.AppliedChangeCount));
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

    [TestMethod]
    public async Task MigrateAsync_WhenTombstonesUsesLegacyIdKey_RebuildsAsCompositeAndKeepsEveryRow()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync(
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES
              ('legacy-1', 'items', '2026-08-09T08:00:00+08:00', 'pc'),
              ('legacy-2', 'recurrences', '2026-08-09T09:00:00+08:00', 'pc'),
              ('legacy-3', 'progress_nodes', '2026-08-09T10:00:00+08:00', 'phone-1')
            """);
        await database.ExecuteAsync("UPDATE meta SET v='1.4' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.IsTrue(result.TombstonesPrimaryKeyRebuilt);
        Assert.IsFalse(result.TombstonesTableCreated);
        CollectionAssert.AreEqual(
            new[] { "tbl", "id" },
            (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        Assert.AreEqual(3L, await database.GetCountAsync("tombstones"));
        var expected = new Dictionary<string, (string DeletedAt, string ByDevice)>
        {
            ["legacy-1"] = ("2026-08-09T08:00:00+08:00", "pc"),
            ["legacy-2"] = ("2026-08-09T09:00:00+08:00", "pc"),
            ["legacy-3"] = ("2026-08-09T10:00:00+08:00", "phone-1"),
        };
        foreach (var row in await ReadTombstonesAsync(database.Path))
        {
            Assert.AreEqual(expected[row.Id].DeletedAt, row.DeletedAt);
            Assert.AreEqual(expected[row.Id].ByDevice, row.ByDevice);
        }
    }

    [TestMethod]
    public async Task MigrateAsync_AfterRebuild_KeepsSameIdInDifferentTables()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync("UPDATE meta SET v='1.4' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await migrator.MigrateAsync();

        await database.ExecuteAsync(
            "INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES('dup', 'items', '2026-08-10T08:00:00+08:00', 'pc')");
        await database.ExecuteAsync(
            "INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES('dup', 'progress_nodes', '2026-08-10T08:00:00+08:00', 'pc')");

        Assert.AreEqual(2L, await ScalarCountAsync(database.Path, "SELECT COUNT(*) FROM tombstones WHERE id='dup'"));
        Assert.AreEqual(2L, await database.GetCountAsync("tombstones"));

        await database.ExecuteAsync(
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device)
            VALUES('dup', 'items', '2026-08-11T08:00:00+08:00', 'phone-2')
            ON CONFLICT(tbl, id) DO UPDATE SET deleted_at=excluded.deleted_at,
              by_device=excluded.by_device
            """);

        Assert.AreEqual(2L, await database.GetCountAsync("tombstones"));
        var itemsRow = (await ReadTombstonesAsync(database.Path)).Single(row => row.Table == "items" && row.Id == "dup");
        Assert.AreEqual("2026-08-11T08:00:00+08:00", itemsRow.DeletedAt);
        Assert.AreEqual("phone-2", itemsRow.ByDevice);
    }

    [TestMethod]
    public async Task MigrateAsync_FreshDatabase_CreatesTombstonesWithCompositeKeyWithoutRebuild()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsFalse(result.TombstonesPrimaryKeyRebuilt);
        CollectionAssert.AreEqual(
            new[] { "tbl", "id" },
            (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        Assert.AreEqual(13, result.AppliedChangeCount);
    }

    [TestMethod]
    public async Task MigrateAsync_WhenTombstonesRebuildFails_RollsBackEntireMigration()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync(
            "INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES('t4', 'items', '2026-08-09T08:00:00+08:00', 'pc')");
        await database.ExecuteAsync(
            """
            CREATE TABLE tombstones_cr021 (
              id TEXT NOT NULL,
              tbl TEXT NOT NULL,
              deleted_at TEXT NOT NULL,
              by_device TEXT NOT NULL DEFAULT '',
              PRIMARY KEY (tbl, id)
            )
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        CollectionAssert.AreEqual(new[] { "id" }, (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual("1.1", await database.GetMetaAsync("schema_version"));
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "remind_at");
    }

    [TestMethod]
    public async Task MigrateAsync_WhenLegacyTombstonesHasEmptyId_AbortsWithDiagnostic()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync(
            "INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES($id, $tbl, $at, $by)",
            ("$id", (object?)null),
            ("$tbl", "items"),
            ("$at", "2026-08-09T08:00:00+08:00"),
            ("$by", "pc"));
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        StringAssert.Contains(exception.Message, "tombstones 迁移中止");
        CollectionAssert.AreEqual(new[] { "id" }, (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task MigrateAsync_RebuildIsIdempotentAcrossRuns()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync(
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES
              ('legacy-1', 'items', '2026-08-09T08:00:00+08:00', 'pc'),
              ('legacy-2', 'recurrences', '2026-08-09T09:00:00+08:00', 'pc'),
              ('legacy-3', 'progress_nodes', '2026-08-09T10:00:00+08:00', 'phone-1')
            """);
        await database.ExecuteAsync("UPDATE meta SET v='1.4' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.IsTrue(first.TombstonesPrimaryKeyRebuilt);
        Assert.IsFalse(second.TombstonesPrimaryKeyRebuilt);
        Assert.AreEqual(0, second.AppliedChangeCount);
        CollectionAssert.AreEqual(
            new[] { "tbl", "id" },
            (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        Assert.AreEqual(3L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task MigrateAsync_WhenLegacyPythonResetsSchemaVersion_DoesNotRebuildTwice()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        await database.ExecuteAsync(LegacyTombstonesDdl);
        await database.ExecuteAsync(
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES
              ('legacy-1', 'items', '2026-08-09T08:00:00+08:00', 'pc'),
              ('legacy-2', 'recurrences', '2026-08-09T09:00:00+08:00', 'pc'),
              ('legacy-3', 'progress_nodes', '2026-08-09T10:00:00+08:00', 'phone-1')
            """);
        await database.ExecuteAsync("UPDATE meta SET v='1.4' WHERE k='schema_version'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        Assert.IsTrue(first.TombstonesPrimaryKeyRebuilt);

        await database.ExecuteAsync("UPDATE meta SET v='1.1' WHERE k='schema_version'");
        var second = await migrator.MigrateAsync();

        Assert.IsFalse(second.TombstonesPrimaryKeyRebuilt);
        Assert.IsTrue(second.SchemaVersionUpdated);
        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(3L, await database.GetCountAsync("tombstones"));
        CollectionAssert.AreEqual(
            new[] { "tbl", "id" },
            (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
    }

    // ─────────────────────── 阶段 A 红灯：schema 1.6 -> 1.7 sync_conflicts ───────────────────────

    /// <summary>构造精确 1.6 状态：先完整迁移到目标版本，再摘除 sync_conflicts 并回写版本号。</summary>
    private static async Task<TemporaryV11Database> CreateV16BaselineAsync()
    {
        var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync("DROP TABLE IF EXISTS sync_conflicts");
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_sync_conflicts_status_time");
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_sync_conflicts_entity");
        await database.ExecuteAsync("UPDATE meta SET v='1.6' WHERE k='schema_version'");
        return database;
    }

    [TestMethod]
    public async Task MigrateAsync_FromV16_CreatesSyncConflictsWithExactDdl()
    {
        await using var database = await CreateV16BaselineAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.AreEqual("1.7", result.SchemaVersion);
        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.SyncConflictsTableCreated, "1.6 -> 1.7 必须创建 sync_conflicts。");
        Assert.AreEqual(1, result.AppliedChangeCount, "真实 1.6 副本迁移只新增 sync_conflicts 一步。");

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(sync_conflicts)";
            await using var reader = await command.ExecuteReaderAsync();
            var columns = new List<(string Name, string Type, bool NotNull, string Default)>();
            while (await reader.ReadAsync())
            {
                columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3) == 1, reader.IsDBNull(4) ? "" : reader.GetString(4)));
            }

            var expected = new[]
            {
                (Name: "conflict_id", Type: "TEXT", NotNull: false, Default: ""),
                (Name: "tbl", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "item_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "field", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "detected_at", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_a_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_a_value_json", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_a_logical_version", Type: "INTEGER", NotNull: true, Default: ""),
                (Name: "op_a_origin_device_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_b_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_b_value_json", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "op_b_logical_version", Type: "INTEGER", NotNull: true, Default: ""),
                (Name: "op_b_origin_device_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "winner_op_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "loser_op_id", Type: "TEXT", NotNull: true, Default: ""),
                (Name: "status", Type: "TEXT", NotNull: true, Default: "'open'"),
                (Name: "resolution", Type: "TEXT", NotNull: true, Default: "''"),
                (Name: "resolution_op_id", Type: "TEXT", NotNull: true, Default: "''"),
                (Name: "resolution_note", Type: "TEXT", NotNull: true, Default: "''"),
                (Name: "resolved_at", Type: "TEXT", NotNull: true, Default: "''"),
            };
            Assert.AreEqual(expected.Length, columns.Count, "sync_conflicts 必须恰好 20 列。");
            for (var index = 0; index < expected.Length; index++)
            {
                Assert.AreEqual(expected[index].Name, columns[index].Name, $"第 {index + 1} 列名。");
                Assert.AreEqual(expected[index].Type, columns[index].Type, $"列 {expected[index].Name} 类型。");
                Assert.AreEqual(expected[index].NotNull, columns[index].NotNull, $"列 {expected[index].Name} NOT NULL。");
                Assert.AreEqual(expected[index].Default, columns[index].Default, $"列 {expected[index].Name} 默认值。");
            }
        }

        CollectionAssert.AreEqual(
            new[] { "conflict_id" },
            (await database.GetPrimaryKeyColumnsAsync("sync_conflicts")).ToList());

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='sync_conflicts'";
            var sql = Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
            foreach (var fragment in new[]
                     {
                         "CHECK (op_a_id < op_b_id)",
                         "CHECK (winner_op_id IN (op_a_id, op_b_id))",
                         "CHECK (loser_op_id IN (op_a_id, op_b_id))",
                         "CHECK (winner_op_id <> loser_op_id)",
                         "status IN ('open','resolved','dismissed')",
                         "resolution IN ('','keep_winner','reapply_loser','custom')",
                     })
            {
                StringAssert.Contains(sql, fragment, $"表 DDL 必须含 {fragment}。");
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT name, tbl_name, sql FROM sqlite_master
                WHERE type='index' AND name LIKE 'idx_sync_conflicts%' ORDER BY name
                """;
            await using var reader = await command.ExecuteReaderAsync();
            var indexes = new List<string>();
            while (await reader.ReadAsync())
            {
                indexes.Add(reader.GetString(0));
            }

            CollectionAssert.AreEqual(
                new[] { "idx_sync_conflicts_entity", "idx_sync_conflicts_status_time" },
                indexes.ToArray());
        }
    }

    [TestMethod]
    public async Task MigrateAsync_FromV16_AddsIndexesOnStatusAndEntity()
    {
        await using var database = await CreateV16BaselineAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await migrator.MigrateAsync();

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA index_info(idx_sync_conflicts_status_time)";
            await using var reader = await command.ExecuteReaderAsync();
            var columns = new List<string>();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(2));
            }

            CollectionAssert.AreEqual(new[] { "status", "detected_at", "conflict_id" }, columns.ToArray());
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA index_info(idx_sync_conflicts_entity)";
            await using var reader = await command.ExecuteReaderAsync();
            var columns = new List<string>();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(2));
            }

            CollectionAssert.AreEqual(new[] { "tbl", "item_id", "field", "detected_at" }, columns.ToArray());
        }
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_RerunIsIdempotent_AppliedChangeCountZero()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.SyncConflictsTableCreated);
        Assert.IsFalse(second.SchemaVersionUpdated);
        Assert.IsTrue(first.SyncConflictsTableCreated);
        Assert.AreEqual(1L, await database.GetCountAsync("items"), "重跑不得改动业务行。");
    }

    [TestMethod]
    public async Task MigrateAsync_WhenFinalSchemaVersionWriteFails_RollsBackSyncConflicts()
    {
        await using var database = await CreateV16BaselineAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_inject_v17_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='1.7'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.6", await database.GetMetaAsync("schema_version"), "版本写失败必须整体回滚。");
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE name IN ('sync_conflicts', 'idx_sync_conflicts_status_time', 'idx_sync_conflicts_entity')
            """;
        Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "表与索引必须回滚到迁移前。");
    }

    private static async Task<List<(string Id, string Table, string DeletedAt, string ByDevice)>> ReadTombstonesAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, tbl, deleted_at, by_device FROM tombstones ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string Id, string Table, string DeletedAt, string ByDevice)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }

    private static async Task<long> ScalarCountAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
