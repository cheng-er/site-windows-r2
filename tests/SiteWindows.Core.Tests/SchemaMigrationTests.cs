using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;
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
    public async Task MigrateAsync_FromV19_PreservesLegacyRowsRelationshipsAndPhotosWhileBackfillingCanonicalContract()
    {
        await using var database = await CreateV19BaselineAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, photos, created_at, updated_at, status,
              due_at, due_updated_at, remind_at, remind_updated_at, category,
              rectify_photos, archived, promoted_to, promoted_from)
            VALUES
              ('legacy-issue', 'issue', '旧问题', '["photos/issue.jpg"]',
               '2026-08-12T08:00:00+08:00', '2026-08-12T09:00:00+08:00', '跟进中',
               '2026-08-13T09:00:00+08:00', '2026-08-12T09:00:00+08:00',
               '2026-08-13T08:00:00+08:00', '2026-08-12T09:01:00+08:00', '安全',
               '["photos/rectify.jpg"]', 0, '', ''),
              ('legacy-task', 'task', '旧任务', '["photos/task.jpg"]',
               '2026-08-12T10:00:00+08:00', '2026-08-12T11:00:00+08:00', '已闭环',
               '', '', '', '', '', '[]', 0, '', 'legacy-note'),
              ('legacy-note', 'note', '旧工作记录', '["photos/note.jpg"]',
               '2026-08-12T12:00:00+08:00', '2026-08-12T12:30:00+08:00', '',
               '', '', '', '', '', '[]', 1, 'legacy-task', '')
            """);
        await database.ExecuteAsync(
            "INSERT INTO timeline(item_id, at, by_end, action, content, event_id) VALUES('legacy-note', '2026-08-12T12:31:00+08:00', 'pc', 'note', '关联仍存在', 'legacy:test:1')");
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES('2026-08-12T12:32:00+08:00', 'create', 'legacy-task', '{}', 0)");

        var countsBefore = new
        {
            Items = await database.GetCountAsync("items"),
            Timeline = await database.GetCountAsync("timeline"),
            Outbox = await database.GetCountAsync("sync_outbox"),
        };
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsFalse(second.CanonicalModelColumnsAdded);
        Assert.AreEqual(0, second.AppliedChangeCount, "canonical 迁移必须幂等。");
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(countsBefore.Items, await database.GetCountAsync("items"));
        Assert.AreEqual(countsBefore.Timeline, await database.GetCountAsync("timeline"));
        Assert.AreEqual(countsBefore.Outbox, await database.GetCountAsync("sync_outbox"));

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, canonical_type, canonical_status, business_date,
                   created_at_ms, updated_at_ms, status_updated_at_ms, due_updated_at_ms, remind_updated_at_ms,
                   photos, rectify_photos, promoted_to, promoted_from
            FROM items
            WHERE id IN ('legacy-issue', 'legacy-task', 'legacy-note')
            ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            rows[reader.GetString(0)] = Enumerable.Range(1, 12)
                .Select(index => reader.GetValue(index).ToString() ?? "")
                .ToArray();
        }

        Assert.AreEqual("FOLLOW_UP", rows["legacy-issue"][1], string.Join(" | ", rows["legacy-issue"]));
        Assert.AreEqual(
            "SITE_ISSUE|FOLLOW_UP|2026-08-12|1786492800000|1786496400000|0|1786496400000|1786496460000|[\"photos/issue.jpg\"]|[\"photos/rectify.jpg\"]||",
            string.Join("|", rows["legacy-issue"]));
        CollectionAssert.AreEqual(
            new[]
            {
                "SITE_ISSUE", "FOLLOW_UP", "2026-08-12",
                "1786492800000", "1786496400000", "0", "1786496400000", "1786496460000",
                "[\"photos/issue.jpg\"]", "[\"photos/rectify.jpg\"]", "", "",
            },
            rows["legacy-issue"]);
        CollectionAssert.AreEqual(
            new[]
            {
                "WORK_TASK", "DONE", "2026-08-12",
                "1786500000000", "1786503600000", "0", "0", "0",
                "[\"photos/task.jpg\"]", "[]", "", "legacy-note",
            },
            rows["legacy-task"]);
        CollectionAssert.AreEqual(
            new[]
            {
                "WORK_NOTE", "OPEN", "2026-08-12",
                "1786507200000", "1786509000000", "0", "0", "0",
                "[\"photos/note.jpg\"]", "[]", "legacy-task", "",
            },
            rows["legacy-note"]);
    }

    [TestMethod]
    public async Task MigrateAsync_FromV20_AddsMobileTombstonesAdditivelyPreservesRowsAndIsIdempotent()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        var itemsBefore = await database.GetCountAsync("items");
        var timelineBefore = await database.GetCountAsync("timeline");
        var c2cTombstonesBefore = await database.GetCountAsync("tombstones");

        // Construct a real 2.0 shape from the current temporary database: later mobile side
        // tables and the independent lifecycle clock are absent, while every 2.0 row remains.
        await database.ExecuteAsync("DROP TABLE mobile_tombstones");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("ALTER TABLE items DROP COLUMN status_updated_at_ms");
        await database.ExecuteAsync("UPDATE meta SET v='2.0' WHERE k='schema_version'");

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", first.SchemaVersion);
        Assert.IsTrue(first.SchemaVersionUpdated);
        Assert.IsTrue(first.MobileTombstonesTableCreated);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(first.MobileCounterpartsTableCreated);
        Assert.AreEqual(3, first.AppliedChangeCount, "2.0 -> 2.3 只能 add-only 创建两个 mobile side table 与独立 lifecycle 版本列。");
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(itemsBefore, await database.GetCountAsync("items"));
        Assert.AreEqual(timelineBefore, await database.GetCountAsync("timeline"));
        Assert.AreEqual(c2cTombstonesBefore, await database.GetCountAsync("tombstones"));
        Assert.AreEqual(0L, await database.GetCountAsync("mobile_tombstones"), "新 side 表不得凭空产生删除记录。");
        Assert.AreEqual(itemsBefore, await database.GetCountAsync("mobile_counterparts"), "历史共同记录必须获得保守的 delete counterpart。 ");
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.MobileTombstonesTableCreated);
        Assert.IsFalse(second.StatusUpdatedAtMillisAdded);
        Assert.IsFalse(second.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadWrite;Pooling=False");
        await connection.OpenAsync();
        var columns = new List<(string Name, string Type, long NotNull, long PrimaryKey)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(mobile_tombstones)";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(5)));
            }
        }

        CollectionAssert.AreEqual(
            new[]
            {
                ("item_id", "TEXT", 1L, 1L),
                ("local_item_id", "TEXT", 1L, 0L),
                ("deleted_at_ms", "INTEGER", 1L, 0L),
                ("origin", "TEXT", 1L, 0L),
                ("last_known_type", "TEXT", 1L, 0L),
            },
            columns);
        await using (var invalid = connection.CreateCommand())
        {
            invalid.CommandText = "INSERT INTO mobile_tombstones(item_id, local_item_id, deleted_at_ms, origin, last_known_type) VALUES('bad', '', 0, 'pc', 'WORK_TASK')";
            await Assert.ThrowsExceptionAsync<SqliteException>(() => invalid.ExecuteNonQueryAsync());
        }

        await using (var valid = connection.CreateCommand())
        {
            valid.CommandText = "INSERT INTO mobile_tombstones(item_id, local_item_id, deleted_at_ms, origin, last_known_type) VALUES('ok', 'pc-1', 1786842000123, 'pc', 'WORK_TASK')";
            Assert.AreEqual(1, await valid.ExecuteNonQueryAsync());
        }
    }

    [TestMethod]
    public async Task MigrateAsync_FromV20_WhenFinalVersionWriteFails_RollsBackMobileTombstoneTable()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync("DROP TABLE mobile_tombstones");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("ALTER TABLE items DROP COLUMN status_updated_at_ms");
        await database.ExecuteAsync("UPDATE meta SET v='2.0' WHERE k='schema_version'");
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_mobile_tombstone_v23_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("2.0", await database.GetMetaAsync("schema_version"));
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mobile_tombstones'";
        Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "版本写失败必须回滚新增 side 表与索引。");
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mobile_counterparts'";
        Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "版本写失败必须回滚 counterpart side 表与索引。");
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "status_updated_at_ms",
            "版本写失败必须回滚独立 lifecycle 版本列。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV21_AddsIndependentStatusVersionWithoutChangingRowsRelationsOrPhotoReferences()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, photos, created_at, updated_at, status, result, closed_at,
              rectify_photos, archived, promoted_to, promoted_from, canonical_type, canonical_status,
              business_date, created_at_ms, updated_at_ms, due_updated_at_ms, remind_updated_at_ms, closed_at_ms)
            VALUES
              ('v21-source', 'note', '历史事实', '["2026-08-13/原图/v21-source/source.jpg"]',
               '2026-08-13T08:00:00+08:00', '2026-08-13T08:10:00+08:00', '', '', '',
               '[]', 1, 'v21-task', '', 'SITE_FACT', 'OPEN', '2026-08-13',
               1786579200000, 1786579800000, 0, 0, 0),
              ('v21-task', 'task', '历史升格任务', '["2026-08-13/原图/v21-source/source.jpg"]',
               '2026-08-13T08:00:00+08:00', '2026-08-13T09:00:00+08:00', '已闭环', '旧闭环结果',
               '2026-08-13T09:00:00+08:00', '["2026-08-13/原图/v21-task/rectify.jpg"]', 0, '', 'v21-source',
               'WORK_TASK', 'DONE', '2026-08-13', 1786579200000, 1786582800000, 0, 0, 1786582800000)
            """);
        await database.ExecuteAsync(
            "INSERT INTO timeline(item_id, at, by_end, action, content, event_id) VALUES('v21-task', '2026-08-13T09:00:00+08:00', 'pc', 'status', '旧闭环', 'v21:timeline')");
        await database.ExecuteAsync(
            "INSERT INTO sync_outbox(at, event, item_id, payload, delivered) VALUES('2026-08-13T09:00:01+08:00', 'promote', 'v21-task', '{\"from_note_id\":\"v21-source\"}', 0)");
        await database.ExecuteAsync(
            "INSERT INTO mobile_tombstones(item_id, local_item_id, deleted_at_ms, origin, last_known_type) VALUES('sj-v21-deleted', 'v21-task', 1786582900000, 'pc', 'WORK_TASK')");
        var countsBefore = new
        {
            Items = await database.GetCountAsync("items"),
            Timeline = await database.GetCountAsync("timeline"),
            Outbox = await database.GetCountAsync("sync_outbox"),
            MobileTombstones = await database.GetCountAsync("mobile_tombstones"),
        };

        // This is a genuine 2.1 shape: historical canonical columns remain, but the later
        // lifecycle clock and counterpart side table have not yet been introduced.
        await database.ExecuteAsync("ALTER TABLE items DROP COLUMN status_updated_at_ms");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("UPDATE meta SET v='2.1' WHERE k='schema_version'");

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", first.SchemaVersion);
        Assert.IsTrue(first.SchemaVersionUpdated);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(first.MobileCounterpartsTableCreated);
        Assert.AreEqual(2, first.AppliedChangeCount, "2.1 -> 2.3 只允许 add-only 加入独立 lifecycle 版本列与 counterpart side table。");
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.StatusUpdatedAtMillisAdded);
        Assert.IsFalse(second.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(countsBefore.Items, await database.GetCountAsync("items"));
        Assert.AreEqual(countsBefore.Timeline, await database.GetCountAsync("timeline"));
        Assert.AreEqual(countsBefore.Outbox, await database.GetCountAsync("sync_outbox"));
        Assert.AreEqual(countsBefore.MobileTombstones, await database.GetCountAsync("mobile_tombstones"));

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, status_updated_at_ms, photos, rectify_photos, archived, promoted_to, promoted_from
            FROM items WHERE id IN ('v21-source', 'v21-task') ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            rows[reader.GetString(0)] = Enumerable.Range(1, 6)
                .Select(index => reader.GetValue(index).ToString() ?? "")
                .ToArray();
        }

        CollectionAssert.AreEqual(
            new[] { "0", "[\"2026-08-13/原图/v21-source/source.jpg\"]", "[]", "1", "v21-task", "" },
            rows["v21-source"],
            "旧非终态不能伪造 status version，升格关系和照片路径必须保留。");
        CollectionAssert.AreEqual(
            new[] { "1786582800000", "[\"2026-08-13/原图/v21-source/source.jpg\"]", "[\"2026-08-13/原图/v21-task/rectify.jpg\"]", "0", "", "v21-source" },
            rows["v21-task"],
            "旧终态仅从已有 closed_at_ms 回填独立 lifecycle 版本，目标附件引用和关系不得丢失。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV21_WhenFinalVersionWriteFails_RollsBackStatusVersionColumn()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync("ALTER TABLE items DROP COLUMN status_updated_at_ms");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("UPDATE meta SET v='2.1' WHERE k='schema_version'");
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_status_version_v23_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("2.1", await database.GetMetaAsync("schema_version"));
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "status_updated_at_ms",
            "最终版本写失败时 lifecycle add-only 列必须随事务回滚。");
        Assert.AreEqual("ok", await ReadIntegrityCheckAsync(database.Path));
    }

    [TestMethod]
    public async Task MigrateAsync_FromV22_BackfillsDurableMobileCounterpartsWithoutOutboxHistory()
    {
        // A real historic 2.2 database has no durable ACK provenance.  Its delivered create row
        // may have been pruned long ago, so the add-only 2.3 migration must conservatively retain
        // every common item as a possible mobile counterpart before a later local delete.
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var factory = new SiteWindows.Core.SiteWindowsCoreFactory();
        var migrator = factory.CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        var writer = factory.OpenWriter(database.Path);
        var active = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "historically shared without retained outbox",
        });
        var archived = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "SITE_FACT",
            Text = "historically promoted source",
        });
        await database.ExecuteAsync(
            "UPDATE items SET archived=1, promoted_to='historic-target' WHERE id=$id",
            ("$id", archived.Id));
        await database.ExecuteAsync("DELETE FROM sync_outbox");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("UPDATE meta SET v='2.2' WHERE k='schema_version'");

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", first.SchemaVersion);
        Assert.IsTrue(first.MobileCounterpartsTableCreated);
        Assert.AreEqual(1, first.AppliedChangeCount, "2.2 -> 2.3 只能新增 counterpart side table；业务行不得重写。");
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.MobileCounterpartsTableCreated);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(2L, await ScalarCountAsync(
            database.Path,
            "SELECT COUNT(*) FROM mobile_counterparts"));
        Assert.AreEqual(active.Id, await ScalarTextAsync(
            database.Path,
            "SELECT mobile_item_id FROM mobile_counterparts WHERE local_item_id='" + active.Id + "'"));
        Assert.AreEqual("migration_2_3", await ScalarTextAsync(
            database.Path,
            "SELECT source FROM mobile_counterparts WHERE local_item_id='" + active.Id + "'"));

        await writer.DeleteAsync(active.Id);
        Assert.AreEqual(active.Id, (await database.GetOutboxAsync()).Single(row => row.Event == "delete").ItemId,
            "已 ACK 但已被 outbox retention 清理的共同记录，升级后仍必须下行 delete tombstone。");

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadWrite;Pooling=False");
        await connection.OpenAsync();
        await using var invalid = connection.CreateCommand();
        invalid.CommandText = "INSERT INTO mobile_counterparts(local_item_id,mobile_item_id,observed_at_ms,source) VALUES('bad','bad',0,'test')";
        await Assert.ThrowsExceptionAsync<SqliteException>(() => invalid.ExecuteNonQueryAsync());
    }

    [TestMethod]
    public async Task MigrateAsync_FromV22_WhenFinalVersionWriteFails_RollsBackMobileCounterpartTable()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        var itemCount = await database.GetCountAsync("items");
        await database.ExecuteAsync("DROP TABLE mobile_counterparts");
        await database.ExecuteAsync("UPDATE meta SET v='2.2' WHERE k='schema_version'");
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_mobile_counterpart_v23_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("2.2", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(itemCount, await database.GetCountAsync("items"));
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mobile_counterparts'";
        Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        Assert.AreEqual("ok", await ReadIntegrityCheckAsync(database.Path));
    }

    [TestMethod]
    public async Task Migrate_IsIdempotentForSjLastStatus()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();
        var columns = await database.GetColumnsAsync("items");

        Assert.AreEqual(19, first.AppliedChangeCount,
            "完整迁移新增既有结构特征、canonical/毫秒特征组、mobile tombstone、counterpart 表及独立 lifecycle 版本列。");
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(first.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.EditLogBatchIdAdded);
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
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.IsTrue(result.RemindAtAdded);
        Assert.IsTrue(result.RemindUpdatedAtAdded);
        Assert.IsTrue(result.RecurrencesTableCreated);
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.IsTrue(result.EditLogBatchIdAdded);
        Assert.AreEqual(19, result.AppliedChangeCount);
        Assert.IsTrue(result.CanonicalModelColumnsAdded);
        Assert.IsTrue(result.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(result.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);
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
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.NextStepsAdded);
        Assert.IsTrue(result.ReminderFiredTableCreated);
        Assert.IsTrue(result.TombstonesTableCreated);
        Assert.IsTrue(result.ProgressNodesLockedAdded);
        Assert.IsFalse(result.RemindAtAdded);
        Assert.IsFalse(result.RemindUpdatedAtAdded);
        Assert.IsFalse(result.RecurrencesTableCreated);
        Assert.IsTrue(result.EditLogBatchIdAdded);
        Assert.AreEqual(16, result.AppliedChangeCount);
        Assert.IsTrue(result.CanonicalModelColumnsAdded);
        Assert.IsTrue(result.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(result.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);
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

        Assert.AreEqual("2.3", first.SchemaVersion);
        Assert.IsTrue(first.ReminderFiredTableCreated);
        Assert.IsTrue(first.TombstonesTableCreated);
        Assert.IsTrue(first.ProgressNodesLockedAdded);
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.AreEqual(15, first.AppliedChangeCount);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(0L, reminderLedgerCount);
        Assert.IsFalse(second.ReminderFiredTableCreated);
        Assert.IsFalse(second.TombstonesTableCreated);
        Assert.IsFalse(second.ProgressNodesLockedAdded);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.AreEqual(reminderLedgerCount, await database.GetCountAsync("reminder_fired"));
    }

    [TestMethod]
    public async Task MigrateAsync_ConcurrentCallsShareTheWriteGateAndBothSucceed()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var results = await Task.WhenAll(migrator.MigrateAsync(), migrator.MigrateAsync());

        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(19, results.Sum(result => result.AppliedChangeCount));
        Assert.AreEqual(1, results.Count(result => result.ReminderFiredTableCreated));
        Assert.AreEqual(1, results.Count(result => result.TombstonesTableCreated));
        Assert.AreEqual(1, results.Count(result => result.ProgressNodesLockedAdded));
        Assert.AreEqual(1, results.Count(result => result.EditLogBatchIdAdded));
        Assert.AreEqual(1, results.Count(result => result.CanonicalModelColumnsAdded));
        Assert.AreEqual(1, results.Count(result => result.StatusUpdatedAtMillisAdded));
        Assert.AreEqual(1, results.Count(result => result.MobileCounterpartsTableCreated));
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(0L, await database.GetCountAsync("reminder_fired"));
    }

    [TestMethod]
    public async Task MigrateAsync_WhenRunTwice_LeavesCountsAndSchemaUnchanged()
    {
        await using var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var firstResult = await migrator.MigrateAsync();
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
        Assert.IsTrue(firstResult.EditLogBatchIdAdded);
        Assert.IsFalse(secondResult.EditLogBatchIdAdded);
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
        Assert.IsTrue(result.EditLogBatchIdAdded);
        Assert.AreEqual(19, result.AppliedChangeCount);
        Assert.IsTrue(result.CanonicalModelColumnsAdded);
        Assert.IsTrue(result.StatusUpdatedAtMillisAdded);
        Assert.IsTrue(result.MobileCounterpartsTableCreated);
        await AssertCanonicalItemContractAsync(database);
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
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsFalse(second.TombstonesPrimaryKeyRebuilt);
        Assert.IsFalse(second.EditLogBatchIdAdded);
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
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);

        await database.ExecuteAsync("UPDATE meta SET v='1.1' WHERE k='schema_version'");
        var second = await migrator.MigrateAsync();

        Assert.IsFalse(second.TombstonesPrimaryKeyRebuilt);
        Assert.IsTrue(second.SchemaVersionUpdated);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(3L, await database.GetCountAsync("tombstones"));
        CollectionAssert.AreEqual(
            new[] { "tbl", "id" },
            (await database.GetPrimaryKeyColumnsAsync("tombstones")).ToList());
        await AssertCanonicalItemContractAsync(database);
    }

    // ─────────────────────── 阶段 B2 红灯：schema 1.6 -> 1.9 sync_conflicts 与审计批次 ───────────────────────

    /// <summary>构造精确 1.6 状态：先完整迁移到目标版本，再摘除后续产物并回写版本号。</summary>
    private static async Task<TemporaryV11Database> CreateV16BaselineAsync()
    {
        var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync("DROP TABLE IF EXISTS sync_conflicts");
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_sync_conflicts_status_time");
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_sync_conflicts_entity");
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_progress_nodes_generation");
        if ((await database.GetColumnsAsync("progress_nodes")).Contains("plan_generation_id", StringComparer.Ordinal))
        {
            await database.ExecuteAsync("ALTER TABLE progress_nodes DROP COLUMN plan_generation_id");
        }

        if ((await database.GetColumnsAsync("edit_log")).Contains("batch_id", StringComparer.Ordinal))
        {
            await database.ExecuteAsync("ALTER TABLE edit_log DROP COLUMN batch_id");
        }

        await RemoveCanonicalItemColumnsAsync(database);
        await database.ExecuteAsync("UPDATE meta SET v='1.6' WHERE k='schema_version'");
        return database;
    }

    [TestMethod]
    public async Task MigrateAsync_FromV16_CreatesSyncConflictsWithExactDdl()
    {
        await using var database = await CreateV16BaselineAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", result.SchemaVersion);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.SyncConflictsTableCreated, "1.6 -> 1.9 必须创建 sync_conflicts。");
        Assert.IsTrue(result.EditLogBatchIdAdded);
        Assert.IsTrue(result.CanonicalModelColumnsAdded);
        Assert.AreEqual(5, result.AppliedChangeCount,
            "真实 1.6 副本还必须 add-only 增加 canonical/毫秒字段组和独立 lifecycle 版本列。");
        Assert.IsTrue(result.StatusUpdatedAtMillisAdded);
        await AssertCanonicalItemContractAsync(database);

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

        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.SyncConflictsTableCreated);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.IsFalse(second.SchemaVersionUpdated);
        Assert.IsTrue(first.SyncConflictsTableCreated);
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(1L, await database.GetCountAsync("items"), "重跑不得改动业务行。");
    }

    [TestMethod]
    public async Task MigrateAsync_WhenFinalSchemaVersionWriteFails_RollsBackSyncConflicts()
    {
        await using var database = await CreateV16BaselineAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_inject_v19_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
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
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "canonical_type",
            "2.0 版本写失败时 canonical 列也必须随同一事务回滚。");
    }

    // ─────────────────────── 阶段 B2 红灯：schema 1.7 -> 1.9 plan_generation_id 与审计批次 ───────────────────────

    private static async Task RemoveCanonicalItemColumnsAsync(TemporaryV11Database database)
    {
        foreach (var column in new[]
                 {
                     "canonical_type", "canonical_status", "business_date", "created_at_ms",
                     "updated_at_ms", "status_updated_at_ms", "due_updated_at_ms", "remind_updated_at_ms", "closed_at_ms",
                 })
        {
            if ((await database.GetColumnsAsync("items")).Contains(column, StringComparer.Ordinal))
            {
                await database.ExecuteAsync($"ALTER TABLE items DROP COLUMN {column}");
            }
        }
    }

    private static async Task AssertCanonicalItemContractAsync(TemporaryV11Database database)
    {
        var expected = new Dictionary<string, (string Type, long NotNull, string DefaultValue)>(StringComparer.Ordinal)
        {
            ["canonical_type"] = ("TEXT", 1L, "''"),
            ["canonical_status"] = ("TEXT", 1L, "''"),
            ["business_date"] = ("TEXT", 1L, "''"),
            ["created_at_ms"] = ("INTEGER", 1L, "0"),
            ["updated_at_ms"] = ("INTEGER", 1L, "0"),
            ["status_updated_at_ms"] = ("INTEGER", 1L, "0"),
            ["due_updated_at_ms"] = ("INTEGER", 1L, "0"),
            ["remind_updated_at_ms"] = ("INTEGER", 1L, "0"),
            ["closed_at_ms"] = ("INTEGER", 1L, "0"),
        };

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(items)";
            await using var reader = await command.ExecuteReaderAsync();
            var actual = new Dictionary<string, (string Type, long NotNull, string DefaultValue)>(StringComparer.Ordinal);
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(1);
                if (!expected.ContainsKey(name))
                {
                    continue;
                }

                actual[name] = (
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? "" : reader.GetString(4));
            }

            CollectionAssert.AreEquivalent(expected.Keys.ToArray(), actual.Keys.ToArray(),
                "2.2 必须恰好添加全部 canonical/毫秒列。");
            foreach (var (name, definition) in expected)
            {
                Assert.AreEqual(definition, actual[name], $"items.{name} 必须保持 add-only 契约定义。");
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT COUNT(*) FROM items
                WHERE canonical_type='' OR canonical_status='' OR business_date=''
                   OR created_at_ms<=0 OR updated_at_ms<=0
                """;
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()),
                "已有业务行必须得到 canonical 类型、生命周期、业务日及源时间毫秒值。");
        }
    }

    /// <summary>
    /// 构造真实 1.9 基线：保留旧字段与数据，移除 2.0 的 add-only canonical 列。
    /// 这避免用“当前库回写版本号”冒充已完成 canonical 迁移的历史副本。
    /// </summary>
    private static async Task<TemporaryV11Database> CreateV19BaselineAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await RemoveCanonicalItemColumnsAsync(database);

        await database.ExecuteAsync("UPDATE meta SET v='1.9' WHERE k='schema_version'");
        return database;
    }

    /// <summary>构造精确 1.7 状态：先完整迁移到目标版本，再摘除代际列与索引并回写版本号。</summary>
    private static async Task<TemporaryV11Database> CreateV17BaselineAsync()
    {
        var database = await TemporaryV11Database.CreateAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        await database.ExecuteAsync("DROP INDEX IF EXISTS idx_progress_nodes_generation");
        if ((await database.GetColumnsAsync("progress_nodes")).Contains("plan_generation_id", StringComparer.Ordinal))
        {
            await database.ExecuteAsync("ALTER TABLE progress_nodes DROP COLUMN plan_generation_id");
        }

        if ((await database.GetColumnsAsync("edit_log")).Contains("batch_id", StringComparer.Ordinal))
        {
            await database.ExecuteAsync("ALTER TABLE edit_log DROP COLUMN batch_id");
        }

        await RemoveCanonicalItemColumnsAsync(database);
        await database.ExecuteAsync("UPDATE meta SET v='1.7' WHERE k='schema_version'");
        return database;
    }

    /// <summary>构造真实 1.8 基线：保留全部 1.8 产物，明确移除未来 1.9 的 batch_id。</summary>
    private static async Task<TemporaryV11Database> CreateV18BaselineAsync()
    {
        var database = await TemporaryV11Database.CreateAsync();
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        if ((await database.GetColumnsAsync("edit_log")).Contains("batch_id", StringComparer.Ordinal))
        {
            await database.ExecuteAsync("ALTER TABLE edit_log DROP COLUMN batch_id");
        }

        await RemoveCanonicalItemColumnsAsync(database);
        await database.ExecuteAsync("UPDATE meta SET v='1.8' WHERE k='schema_version'");
        return database;
    }

    [TestMethod]
    public async Task MigrateAsync_FromV18_AddsBatchIdExactlyPreservesLegacyRowsAndIsIdempotent()
    {
        await using var database = await CreateV18BaselineAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES
              ('2026-08-12T08:00:00+08:00', 'pc', 'items', 'legacy-1', 'status', 'update', 'a', 'b', 'success'),
              ('2026-08-12T08:01:00+08:00', 'pc', 'items', 'legacy-2', 'text', 'update', 'c', 'd', 'success')
            """);
        var countsBefore = await ReadUserTableCountsAsync(database.Path);
        Assert.AreEqual(16, countsBefore.Count, "1.8 基线必须保留既有用户表、mobile_tombstones 与 mobile_counterparts。");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", first.SchemaVersion);
        Assert.AreEqual(3, first.AppliedChangeCount);
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.IsFalse(second.CanonicalModelColumnsAdded);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        await AssertCanonicalItemContractAsync(database);

        var batchColumn = await ReadEditLogBatchColumnInfoAsync(database.Path);
        Assert.IsNotNull(batchColumn, "edit_log.batch_id 必须存在。");
        Assert.AreEqual("TEXT", batchColumn!.Type);
        Assert.AreEqual(1L, batchColumn.NotNull);
        Assert.AreEqual("''", batchColumn.DefaultValue);
        Assert.AreEqual(0L, batchColumn.PrimaryKey);
        Assert.AreEqual(2L, await ScalarCountAsync(database.Path, "SELECT COUNT(*) FROM edit_log WHERE batch_id=''"));
        Assert.AreEqual("ok", await ReadIntegrityCheckAsync(database.Path));
        AssertUserTableCountsEqual(countsBefore, await ReadUserTableCountsAsync(database.Path));
    }

    [DataTestMethod]
    [DataRow("wrong-type")]
    [DataRow("nullable")]
    [DataRow("wrong-default")]
    [DataRow("primary-key")]
    public async Task MigrateAsync_FromV18_WhenBatchIdColumnMalformed_ThrowsBeforeVersionWriteAndLeavesZeroWrites(string variant)
    {
        await using var database = await CreateV18BaselineAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES('2026-08-12T08:00:00+08:00', 'pc', 'items', 'legacy-malformed', 'status', 'update', 'a', 'b', 'success')
            """);
        await InstallMalformedEditLogBatchColumnAsync(database, variant);
        var countsBefore = await ReadUserTableCountsAsync(database.Path);
        var tableSqlBefore = await ReadTableSqlAsync(database.Path, "edit_log");
        var columnBefore = await ReadEditLogBatchColumnInfoAsync(database.Path);
        Assert.IsNotNull(columnBefore);
        Assert.IsFalse(IsExactBatchIdColumn(columnBefore!), $"{variant} 必须构造出畸形 batch_id 列。");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.8", await database.GetMetaAsync("schema_version"), "畸形列必须在版本写入前中止迁移。");
        Assert.AreEqual(tableSqlBefore, await ReadTableSqlAsync(database.Path, "edit_log"), "迁移不得猜测、修复或重建畸形列。");
        AssertUserTableCountsEqual(countsBefore, await ReadUserTableCountsAsync(database.Path));
    }

    [TestMethod]
    public async Task MigrateAsync_FromV18_WhenVersionWriteFails_RollsBackBatchIdColumn()
    {
        await using var database = await CreateV18BaselineAsync();
        var countsBefore = await ReadUserTableCountsAsync(database.Path);
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_inject_v19_batch_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.8", await database.GetMetaAsync("schema_version"));
        Assert.IsNull(await ReadEditLogBatchColumnInfoAsync(database.Path), "版本写失败必须回滚先前 ALTER TABLE 的 batch_id 列。");
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "canonical_type");
        Assert.AreEqual("ok", await ReadIntegrityCheckAsync(database.Path));
        AssertUserTableCountsEqual(countsBefore, await ReadUserTableCountsAsync(database.Path));
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_AddsPlanGenerationColumnAndIndexWithExactDdl()
    {
        await using var database = await CreateV17BaselineAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", result.SchemaVersion);
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(result.ProgressNodesPlanGenerationAdded, "1.7 -> 1.9 必须新增代际列。");
        Assert.IsTrue(result.EditLogBatchIdAdded);
        Assert.IsTrue(result.CanonicalModelColumnsAdded);
        Assert.AreEqual(4, result.AppliedChangeCount,
            "真实 1.7 副本还必须 add-only 新增 canonical/毫秒字段组和独立 lifecycle 版本列。");
        Assert.IsTrue(result.StatusUpdatedAtMillisAdded);
        await AssertCanonicalItemContractAsync(database);

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info('progress_nodes') WHERE name='plan_generation_id'";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync(), "迁移后 progress_nodes 必须包含 plan_generation_id。");
            Assert.AreEqual("plan_generation_id", reader.GetString(0));
            Assert.AreEqual("TEXT", reader.GetString(1));
            Assert.AreEqual(1L, reader.GetInt64(2));
            Assert.AreEqual("''", reader.GetString(3));
            Assert.IsFalse(await reader.ReadAsync(), "plan_generation_id 只能有一列。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA index_info(idx_progress_nodes_generation)";
            await using var reader = await command.ExecuteReaderAsync();
            var columns = new List<string>();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(2));
            }

            CollectionAssert.AreEqual(new[] { "plan_generation_id", "id" }, columns.ToArray(), "索引列序必须为 (plan_generation_id, id)。");
        }
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17Baseline_RerunIsIdempotent_AppliedChangeCountZero()
    {
        await using var database = await CreateV17BaselineAsync();
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);
        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(4, first.AppliedChangeCount);
        Assert.IsTrue(first.ProgressNodesPlanGenerationAdded);
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.ProgressNodesPlanGenerationAdded);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.IsFalse(second.CanonicalModelColumnsAdded);
        Assert.IsFalse(second.SchemaVersionUpdated);
        await AssertCanonicalItemContractAsync(database);
        Assert.AreEqual(1L, await database.GetCountAsync("items"), "重跑不得改动业务行。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_KeepsExistingRowsEmptyAndProducesNoOperations()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at, locked, locked_at, locked_by)
            VALUES
              ('n1', '1', '节点一', '2026-08-11T08:00:00+08:00', 0, '', ''),
              ('n2', '2', '节点二', '2026-08-11T09:00:00+08:00', 1, '2026-08-11T09:00:00+08:00', 'pc')
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var result = await migrator.MigrateAsync();

        Assert.IsTrue(result.ProgressNodesPlanGenerationAdded);
        Assert.IsTrue(result.EditLogBatchIdAdded);
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM progress_nodes WHERE plan_generation_id=''";
            Assert.AreEqual(2L, Convert.ToInt64(await command.ExecuteScalarAsync()), "既有行必须保留空代际。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM replication_ops";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "迁移不得产生复制 operation。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM replication_field_versions";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "迁移不得产生 field version。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM edit_log";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "迁移不得产生审计。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM tombstones";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "迁移不得产生墓碑。");
        }
    }

    [TestMethod]
    public async Task MigrateAsync_WhenFinalSchemaVersionWriteFails_RollsBackPlanGenerationColumnAndIndex()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_inject_v19_plan_fail
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version' AND NEW.v='2.3'
            BEGIN
              SELECT RAISE(ABORT, 'injected');
            END
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "版本写失败必须整体回滚。");
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='idx_progress_nodes_generation'";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "索引必须回滚到迁移前。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('progress_nodes') WHERE name='plan_generation_id'";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "列必须回滚到迁移前。");
        }
        CollectionAssert.DoesNotContain((await database.GetColumnsAsync("items")).ToList(), "canonical_type");
    }

    // ─────────────────── 阶段 B2：同名畸形结构必须显式失败，禁止静默写成目标版本 ───────────────────

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenPlanGenerationColumnMalformed_ThrowsAndKeepsV17()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT 'x'");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "畸形同名列必须中止迁移并保持 1.7。");
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT dflt_value FROM pragma_table_info('progress_nodes') WHERE name='plan_generation_id'";
        Assert.AreEqual("'x'", Convert.ToString(await command.ExecuteScalarAsync()), "迁移不得猜测/重建已有列。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenGenerationIndexColumnOrderWrong_ThrowsAndKeepsV17()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE INDEX idx_progress_nodes_generation ON progress_nodes(id)");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "列序错误的同名索引必须中止迁移并保持 1.7。");
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_index_info('idx_progress_nodes_generation')";
        var indexColumns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexColumns.Add(reader.GetString(0));
            }
        }

        CollectionAssert.AreEqual(new[] { "id" }, indexColumns.ToArray(), "迁移不得猜测/重建已有索引。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenOnlyIndexMissing_AddsIndexCountsOne_ThenRerunZero()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var first = await migrator.MigrateAsync();
        var second = await migrator.MigrateAsync();

        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
        Assert.IsTrue(first.ProgressNodesPlanGenerationAdded, "只缺索引时补齐索引也必须计入代际 feature。");
        Assert.IsTrue(first.EditLogBatchIdAdded);
        Assert.IsTrue(first.CanonicalModelColumnsAdded);
        Assert.IsTrue(first.StatusUpdatedAtMillisAdded);
        Assert.AreEqual(4, first.AppliedChangeCount);
        Assert.IsFalse(second.ProgressNodesPlanGenerationAdded);
        Assert.IsFalse(second.EditLogBatchIdAdded);
        Assert.IsFalse(second.CanonicalModelColumnsAdded);
        Assert.IsFalse(second.StatusUpdatedAtMillisAdded);
        Assert.AreEqual(0, second.AppliedChangeCount);
        await AssertCanonicalItemContractAsync(database);

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_index_info('idx_progress_nodes_generation')";
        var indexColumns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexColumns.Add(reader.GetString(0));
            }
        }

        CollectionAssert.AreEqual(
            new[] { "plan_generation_id", "id" },
            indexColumns.ToArray(),
            "补齐的索引列序必须为 (plan_generation_id, id)。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenColumnNocaseCollationAndIndexMissing_ThrowsRollsBackAndKeepsV17()
    {
        // 列声明 COLLATE NOCASE 时，本轮新建索引会继承非 BINARY collation。
        // 写 schema 1.9 前必须二次 exact 自省：失败则整体回滚本轮新建索引，schema 保持 1.7。
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT COLLATE NOCASE NOT NULL DEFAULT ''");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "NOCASE 列新建索引必须回滚并保持 1.7。");
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='idx_progress_nodes_generation'";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "本轮新建索引必须随事务回滚。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('progress_nodes') WHERE name='plan_generation_id'";
            Assert.AreEqual(1L, Convert.ToInt64(await command.ExecuteScalarAsync()), "既有列必须保留，不得猜测/重建。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='progress_nodes'";
            var sql = Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
            Assert.IsTrue(sql.Contains("COLLATE NOCASE", StringComparison.OrdinalIgnoreCase), "既有列 collation 必须原样保留。");
        }

        Assert.AreEqual(1L, await database.GetCountAsync("items"), "其他快照不变。");
        Assert.AreEqual(0L, await database.GetCountAsync("replication_ops"), "迁移失败不得产生复制操作。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenGenerationIndexUsesNocaseCollation_ThrowsAndKeepsV17()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE INDEX idx_progress_nodes_generation ON progress_nodes(plan_generation_id COLLATE NOCASE, id)");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "COLLATE NOCASE 索引必须中止迁移并保持 1.7。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenGenerationIndexUsesDesc_ThrowsAndKeepsV17()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE INDEX idx_progress_nodes_generation ON progress_nodes(plan_generation_id DESC, id)");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "DESC 索引必须中止迁移并保持 1.7。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenGenerationIndexHasExtraKeyColumn_ThrowsAndKeepsV17()
    {
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync(
            "CREATE INDEX idx_progress_nodes_generation ON progress_nodes(plan_generation_id, id, sequence)");
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "第三个 key 列必须中止迁移并保持 1.7。");
    }

    [TestMethod]
    public async Task MigrateAsync_FromV17_WhenPlanGenerationColumnIsPrimaryKey_ThrowsAndKeepsV17()
    {
        // SQLite 不允许 ALTER TABLE ADD COLUMN 增加 PRIMARY KEY 列：要构造 pk=1 的同名列必须先整表重建。
        // 即便现实路径极难出现，产品检查仍必须拒绝 pk≠0，禁止任何“同名即可”的猜测。
        await using var database = await CreateV17BaselineAsync();
        await database.ExecuteAsync(
            """
            ALTER TABLE progress_nodes RENAME TO progress_nodes_cr034;
            CREATE TABLE progress_nodes (
              id TEXT NOT NULL,
              sequence TEXT NOT NULL DEFAULT '',
              title TEXT NOT NULL DEFAULT '',
              level1 TEXT NOT NULL DEFAULT '',
              unit TEXT NOT NULL DEFAULT '',
              workface TEXT NOT NULL DEFAULT '',
              hierarchy TEXT NOT NULL DEFAULT '',
              is_summary INTEGER NOT NULL DEFAULT 0,
              is_leaf INTEGER NOT NULL DEFAULT 0,
              status TEXT NOT NULL DEFAULT '',
              planned_start TEXT NOT NULL DEFAULT '',
              target_finish TEXT NOT NULL DEFAULT '',
              latest_progress TEXT NOT NULL DEFAULT '',
              actual_finish_date TEXT NOT NULL DEFAULT '',
              updated_at TEXT NOT NULL DEFAULT '',
              delay_reason TEXT NOT NULL DEFAULT '',
              impact_assessment TEXT NOT NULL DEFAULT '',
              recovery_action TEXT NOT NULL DEFAULT '',
              delay_note TEXT NOT NULL DEFAULT '',
              needs_report INTEGER NOT NULL DEFAULT 0,
              gantt TEXT NOT NULL DEFAULT '{}',
              source TEXT NOT NULL DEFAULT '{}',
              locked INTEGER NOT NULL DEFAULT 0,
              locked_at TEXT NOT NULL DEFAULT '',
              locked_by TEXT NOT NULL DEFAULT '',
              plan_generation_id TEXT NOT NULL DEFAULT '',
              PRIMARY KEY (id, plan_generation_id)
            );
            INSERT INTO progress_nodes(
              id, sequence, title, level1, unit, workface, hierarchy, is_summary, is_leaf, status,
              planned_start, target_finish, latest_progress, actual_finish_date, updated_at,
              delay_reason, impact_assessment, recovery_action, delay_note, needs_report,
              gantt, source, locked, locked_at, locked_by, plan_generation_id)
            SELECT id, sequence, title, level1, unit, workface, hierarchy, is_summary, is_leaf, status,
              planned_start, target_finish, latest_progress, actual_finish_date, updated_at,
              delay_reason, impact_assessment, recovery_action, delay_note, needs_report,
              gantt, source, locked, locked_at, locked_by, ''
            FROM progress_nodes_cr034;
            DROP TABLE progress_nodes_cr034;
            """);
        var migrator = new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => migrator.MigrateAsync());

        Assert.AreEqual("1.7", await database.GetMetaAsync("schema_version"), "pk≠0 的列必须中止迁移并保持 1.7。");
    }

    private static async Task InstallMalformedEditLogBatchColumnAsync(TemporaryV11Database database, string variant)
    {
        switch (variant)
        {
            case "wrong-type":
                await database.ExecuteAsync("ALTER TABLE edit_log ADD COLUMN batch_id INTEGER NOT NULL DEFAULT ''");
                return;
            case "nullable":
                await database.ExecuteAsync("ALTER TABLE edit_log ADD COLUMN batch_id TEXT");
                return;
            case "wrong-default":
                await database.ExecuteAsync("ALTER TABLE edit_log ADD COLUMN batch_id TEXT NOT NULL DEFAULT 'wrong'");
                return;
            case "primary-key":
                await database.ExecuteAsync(
                    """
                    ALTER TABLE edit_log RENAME TO edit_log_b2_malformed_source;
                    CREATE TABLE edit_log (
                      id INTEGER NOT NULL,
                      at TEXT NOT NULL,
                      source TEXT NOT NULL,
                      tbl TEXT NOT NULL,
                      item_id TEXT NOT NULL,
                      field TEXT NOT NULL DEFAULT '',
                      op TEXT NOT NULL DEFAULT 'update',
                      old_value TEXT NOT NULL DEFAULT '',
                      new_value TEXT NOT NULL DEFAULT '',
                      result TEXT NOT NULL DEFAULT 'success',
                      batch_id TEXT NOT NULL PRIMARY KEY
                    );
                    INSERT INTO edit_log(id, at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
                    SELECT id, at, source, tbl, item_id, field, op, old_value, new_value, result, printf('legacy-%d', id)
                    FROM edit_log_b2_malformed_source;
                    DROP TABLE edit_log_b2_malformed_source;
                    """);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, "未知 batch_id 畸形列变体。");
        }
    }

    private static async Task<EditLogColumnInfo?> ReadEditLogBatchColumnInfoAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(edit_log)";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!string.Equals(reader.GetString(1), "batch_id", StringComparison.Ordinal))
            {
                continue;
            }

            return new EditLogColumnInfo(
                reader.GetString(2),
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5));
        }

        return null;
    }

    private static bool IsExactBatchIdColumn(EditLogColumnInfo column) =>
        column is { Type: "TEXT", NotNull: 1, DefaultValue: "''", PrimaryKey: 0 };

    private static async Task<string> ReadIntegrityCheckAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<string> ReadTableSqlAsync(string path, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=$table";
        command.Parameters.AddWithValue("$table", table);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<IReadOnlyDictionary<string, long>> ReadUserTableCountsAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var tableCommand = connection.CreateCommand())
        {
            tableCommand.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            await using var reader = await tableCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = $"SELECT COUNT(*) FROM {QuoteIdentifier(table)}";
            counts.Add(table, Convert.ToInt64(await countCommand.ExecuteScalarAsync()));
        }

        return counts;
    }

    private static void AssertUserTableCountsEqual(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual)
    {
        Assert.AreEqual(expected.Count, actual.Count, "用户表数量不得变化。");
        foreach (var (table, expectedCount) in expected)
        {
            Assert.IsTrue(actual.TryGetValue(table, out var actualCount), $"用户表 {table} 不得丢失。");
            Assert.AreEqual(expectedCount, actualCount, $"用户表 {table} 行数不得变化。");
        }
    }

    private static string QuoteIdentifier(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private sealed record EditLogColumnInfo(string Type, long NotNull, string? DefaultValue, long PrimaryKey);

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

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }
}
