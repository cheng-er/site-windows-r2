using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-031：schema 1.6 迁移、shadow journal 原语与全部领域写者集成（设计 33 §2）。</summary>
[TestClass]
public sealed class ReplicationShadowWriterTests
{
    // ─────────────────────────── 迁移（§2.1） ───────────────────────────

    [TestMethod]
    public async Task Migrate_To16_CreatesThreeReplicationTablesAndTimelineIdentity()
    {
        await using var database = await CreateLegacyDatabaseAsync();

        var result = await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        Assert.AreEqual("2.3", result.SchemaVersion);
        Assert.IsTrue(result.ReplicationOpsTableCreated);
        Assert.IsTrue(result.ReplicationFieldVersionsTableCreated);
        Assert.IsTrue(result.ReplicationPeerCursorsTableCreated);
        Assert.IsTrue(result.TimelineEventIdAdded);

        await using var connection = await OpenReadOnlyAsync(database.Path);
        foreach (var table in new[] { "replication_ops", "replication_field_versions", "replication_peer_cursors" })
        {
            Assert.AreEqual(
                1L,
                await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}'"));
        }

        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_replication_ops_origin'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_replication_ops_field'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_replication_ops_batch'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_replication_field_versions_op'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_timeline_event_id'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='trg_timeline_event_id_insert'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='trg_timeline_event_id_update'"));
        Assert.AreEqual("shadow", await ScalarTextAsync(connection, "SELECT v FROM meta WHERE k='replication_v2_mode'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM meta WHERE k='replication_endpoint_generation' OR k='replication_baseline_id'"));
    }

    [TestMethod]
    public async Task Migrate_To16_TablesMatchFrozenDdlExactly()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        await using var connection = await OpenReadOnlyAsync(database.Path);
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_ops') WHERE name='relay_seq' AND pk=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_ops') WHERE name='op_id' AND \"notnull\"=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_ops') WHERE name='origin_seq' AND \"notnull\"=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_ops') WHERE name='base_op_id' AND dflt_value IS NOT NULL"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_ops') WHERE name='kind' AND dflt_value IS NULL"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_index_list('replication_ops') WHERE name='sqlite_autoindex_replication_ops_1' AND origin='u'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_index_list('replication_ops') WHERE name='sqlite_autoindex_replication_ops_2' AND origin='u'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_field_versions') WHERE name='tbl' AND pk=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_field_versions') WHERE name='logical_version' AND \"notnull\"=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('replication_peer_cursors') WHERE name='relay_cursor' AND \"notnull\"=1"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('timeline') WHERE name='event_id' AND \"notnull\"=1"));
    }

    [TestMethod]
    public async Task Migrate_To16_BackfillsLegacyEventIdsAndKeepsRows()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('legacy-1', 'task', '旧事项', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00');
            INSERT INTO timeline(item_id, at, by_end, action, content) VALUES('legacy-1', '2026-08-08T08:00:00+08:00', 'pc', 'create', '旧时间线');
            """);
        var timelineCount = await database.GetCountAsync("timeline");
        var ids = await ReadTimelineIdsAsync(database.Path);

        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        var deviceId = await database.GetMetaAsync("device_id");
        var eventIds = await ReadTimelineEventIdsAsync(database.Path);
        Assert.AreEqual(ids.Count, eventIds.Count);
        for (var index = 0; index < ids.Count; index++)
        {
            Assert.AreEqual($"legacy:{deviceId}:{ids[index]}", eventIds[index], "回填必须为 legacy:{device_id}:{id}。");
        }

        Assert.AreEqual(timelineCount, await database.GetCountAsync("timeline"));
    }

    [TestMethod]
    public async Task Migrate_To16_ReusesDeviceIdWhenPresent()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO meta(k, v) VALUES('device_id', 'pc-fixed00') ON CONFLICT(k) DO UPDATE SET v=excluded.v");
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('legacy-1', 'task', '旧事项', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00');" +
            "INSERT INTO timeline(item_id, at, by_end, action, content) VALUES('legacy-1', '2026-08-08T08:00:00+08:00', 'pc', 'create', '旧时间线');");

        var result = await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        Assert.AreEqual("pc-fixed00", await database.GetMetaAsync("device_id"));
        Assert.AreEqual("2.3", result.SchemaVersion);
        var eventIds = await ReadTimelineEventIdsAsync(database.Path);
        Assert.IsTrue(eventIds.All(id => id.StartsWith("legacy:pc-fixed00:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Migrate_To16_PreservesBusinessCounts()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = new Dictionary<string, long>
        {
            ["items"] = await database.GetCountAsync("items"),
            ["edit_log"] = await database.GetCountAsync("edit_log"),
            ["recurrences"] = await database.GetCountAsync("recurrences"),
            ["progress_nodes"] = await database.GetCountAsync("progress_nodes"),
            ["daily_logs"] = await database.GetCountAsync("daily_logs"),
            ["meta"] = await database.GetCountAsync("meta"),
            ["tombstones"] = await database.GetCountAsync("tombstones"),
        };

        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        foreach (var (table, count) in before)
        {
            Assert.AreEqual(count, await database.GetCountAsync(table), $"{table} 计数必须不变。");
        }

        await using var connection = await OpenReadOnlyAsync(database.Path);
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM replication_ops"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM replication_field_versions"));
    }

    [TestMethod]
    public async Task Migrate_To16_IsIdempotentOnRerun()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var migrator = new SiteWindowsCoreFactory().CreateMigrator(database.Path);
        await migrator.MigrateAsync();
        var eventIdsAfterFirst = await ReadTimelineEventIdsAsync(database.Path);
        var metaCount = await database.GetCountAsync("meta");

        var second = await migrator.MigrateAsync();

        Assert.AreEqual(0, second.AppliedChangeCount);
        Assert.IsFalse(second.ReplicationOpsTableCreated);
        Assert.IsFalse(second.ReplicationFieldVersionsTableCreated);
        Assert.IsFalse(second.ReplicationPeerCursorsTableCreated);
        Assert.IsFalse(second.TimelineEventIdAdded);
        Assert.IsFalse(second.SchemaVersionUpdated);
        Assert.AreEqual(metaCount, await database.GetCountAsync("meta"));
        CollectionAssert.AreEqual(eventIdsAfterFirst, await ReadTimelineEventIdsAsync(database.Path));
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
    }

    [TestMethod]
    public async Task Migrate_To16_ConcurrentCallsSerializeAndBothSucceed()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        var migrator = new SiteWindowsCoreFactory().CreateMigrator(database.Path);

        var results = await Task.WhenAll(migrator.MigrateAsync(), migrator.MigrateAsync());

        Assert.AreEqual(1, results.Count(result => result.ReplicationOpsTableCreated));
        Assert.AreEqual(1, results.Count(result => result.SchemaVersionUpdated));
        Assert.AreEqual("2.3", await database.GetMetaAsync("schema_version"));
    }

    [TestMethod]
    public async Task Migrate_To16_FailureRollsBackEntireStep()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER fail_schema_version
            BEFORE UPDATE OF v ON meta
            WHEN NEW.k='schema_version'
            BEGIN SELECT RAISE(ABORT, 'injected'); END
            """);

        await Assert.ThrowsExceptionAsync<SqliteException>(
            () => new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync());

        await using var connection = await OpenReadOnlyAsync(database.Path);
        Assert.AreEqual("1.1", await ScalarTextAsync(connection, "SELECT v FROM meta WHERE k='schema_version'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='replication_ops'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='replication_field_versions'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='replication_peer_cursors'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='idx_timeline_event_id'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name='trg_timeline_event_id_insert'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM meta WHERE k='replication_v2_mode'"));
        Assert.AreEqual(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('timeline') WHERE name='event_id'"));
    }

    [TestMethod]
    public async Task Migrate_To16_DuplicateNonEmptyEventIdStopsWithoutGuessing()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('legacy-1', 'task', '旧事项', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00');" +
            "INSERT INTO timeline(item_id, at, by_end, action, content) VALUES('legacy-1', '2026-08-08T08:00:00+08:00', 'pc', 'create', '旧时间线一');" +
            "INSERT INTO timeline(item_id, at, by_end, action, content) VALUES('legacy-1', '2026-08-08T09:00:00+08:00', 'pc', 'note', '旧时间线二');");
        await database.ExecuteAsync("ALTER TABLE timeline ADD COLUMN event_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync("UPDATE timeline SET event_id='dup' WHERE id=(SELECT MIN(id) FROM timeline)");
        await database.ExecuteAsync("UPDATE timeline SET event_id='dup' WHERE id=(SELECT MAX(id) FROM timeline)");
        await database.ExecuteAsync("UPDATE meta SET v='1.5' WHERE k='schema_version'");

        await Assert.ThrowsExceptionAsync<SqliteException>(
            () => new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync());

        Assert.AreEqual("1.5", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, "SELECT COUNT(*) FROM sqlite_master WHERE name='replication_ops'"));
    }

    [TestMethod]
    public async Task Migrate_To16_EmptyEventIdRowIsHealedByLegacyRule()
    {
        await using var database = await CreateLegacyDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('legacy-1', 'task', '旧事项', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00');" +
            "INSERT INTO timeline(item_id, at, by_end, action, content) VALUES('legacy-1', '2026-08-08T08:00:00+08:00', 'pc', 'create', '旧时间线');");
        await database.ExecuteAsync("ALTER TABLE timeline ADD COLUMN event_id TEXT NOT NULL DEFAULT ''");
        await database.ExecuteAsync("UPDATE meta SET v='1.5' WHERE k='schema_version'");

        var result = await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        Assert.AreEqual("2.3", result.SchemaVersion);
        await using var connection = await OpenReadOnlyAsync(database.Path);
        Assert.AreEqual(
            0L,
            await ScalarLongAsync(
                connection,
                "SELECT COUNT(*) FROM timeline WHERE event_id='' OR event_id NOT LIKE 'legacy:%'"));
        Assert.AreEqual(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM timeline"));
    }

    [TestMethod]
    public async Task Migrate_RejectsUnsupportedFutureVersions()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync("UPDATE meta SET v='2.4' WHERE k='schema_version'");

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync());
    }

    // ─────────────────────────── journal 原语（§2.2） ───────────────────────────

    [TestMethod]
    public async Task Journal_OneTransactionOneBatchAndOneLogicalVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await using var connection = await OpenWriteAsync(database.Path);
        using var transaction = connection.BeginTransaction(deferred: false);
        var collector = new ReplicationCollector();
        var at = "2026-08-11T10:00:00.000+08:00";
        collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
        collector.AddRegister("items", "a", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
        collector.AddRegister("recurrences", "r", "enabled", "set", JsonSerializer.SerializeToElement(1), at);
        await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, default);
        transaction.Commit();
        connection.Close();

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(3, ops.Count);
        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count());
        Assert.AreEqual(1, ops.Select(op => op.LogicalVersion).Distinct().Count());
        Assert.AreEqual(1L, ops[0].LogicalVersion);
    }

    [TestMethod]
    public async Task Journal_OperationsAreOrderedOrdinallyAndSequencesAreContiguous()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        await using var connection = await OpenWriteAsync(database.Path);
        using var transaction = connection.BeginTransaction(deferred: false);
        var collector = new ReplicationCollector();
        var at = "2026-08-11T10:00:00.000+08:00";
        collector.AddRegister("items", "z", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
        collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
        collector.AddRegister("recurrences", "r", "enabled", "set", JsonSerializer.SerializeToElement(1), at);
        await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, default);
        transaction.Commit();
        connection.Close();

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual("items", ops[0].Tbl);
        Assert.AreEqual("a", ops[0].ItemId);
        Assert.AreEqual("text", ops[0].Field);
        Assert.AreEqual("items", ops[1].Tbl);
        Assert.AreEqual("z", ops[1].ItemId);
        Assert.AreEqual("recurrences", ops[2].Tbl);
        for (var index = 0; index < ops.Count; index++)
        {
            Assert.AreEqual(deviceId, ops[index].OriginDeviceId);
            Assert.AreEqual(index + 1L, ops[index].OriginSeq);
            Assert.AreEqual(index + 1L, ops[index].RelaySeq);
        }
    }

    [TestMethod]
    public async Task Journal_NoOpFilteringKeepsPersistedSequencesContiguousAcrossTransactions()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
            collector.AddRegister("items", "b", "status", "set", JsonSerializer.SerializeToElement("未开始"), at);
            collector.AddRegister("recurrences", "r", "enabled", "set", JsonSerializer.SerializeToElement(1), at);
            collector.AddRegister("recurrences", "r", "template", "set", JsonSerializer.SerializeToElement(new { text = "旧模板" }), at);
        });

        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
            collector.AddRegister("items", "b", "status", "set", JsonSerializer.SerializeToElement("进行中"), at);
            collector.AddRegister("recurrences", "r", "enabled", "set", JsonSerializer.SerializeToElement(1), at);
            collector.AddRegister("recurrences", "r", "template", "set", JsonSerializer.SerializeToElement(new { text = "新模板" }), at);
        });
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "c", "text", "set", JsonSerializer.SerializeToElement("下一事务"), at));

        var ops = await ReadOpsAsync(database.Path);
        CollectionAssert.AreEqual(
            Enumerable.Range(1, ops.Count).Select(value => (long)value).ToList(),
            ops.Select(op => op.OriginSeq).ToList(),
            "no-op 过滤不得消耗本地 origin_seq。下一事务必须紧接最后一条已落盘操作。");
        CollectionAssert.AreEqual(
            Enumerable.Range(1, ops.Count).Select(value => (long)value).ToList(),
            ops.Select(op => op.RelaySeq).ToList());
        CollectionAssert.AreEqual(
            new[] { "status", "template" },
            ops.Where(op => op.LogicalVersion == 2).Select(op => op.Field).ToArray());
    }

    [TestMethod]
    public async Task Journal_ConsecutiveTransactionsIncreaseLogicalVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at));
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("乙"), at));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1L, ops[0].LogicalVersion);
        Assert.AreEqual(2L, ops[1].LogicalVersion);
        Assert.AreEqual(ops[0].OpId, ops[1].BaseOpId);
    }

    [TestMethod]
    public async Task Journal_ObservesPreseededHigherImportedLogicalVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        await database.ExecuteAsync(
            """
            INSERT INTO replication_ops(op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at)
            VALUES('00000000000000000000000000000001', 'pc-remote', 1, '00000000000000000000000000000002', 'items', 'r', 'text', 'set', '"远程"', 100, '', '2026-08-11T10:00:00.000+08:00')
            """);

        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("本地"), "2026-08-11T10:01:00.000+08:00"));

        var ops = await ReadOpsAsync(database.Path);
        var local = ops.Single(op => op.OriginDeviceId == deviceId);
        Assert.AreEqual(101L, local.LogicalVersion, "本地事务必须观察到已导入的更高版本。");
    }

    [TestMethod]
    public async Task Journal_DoesNotReusePreseededLocalOriginSeq()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        await database.ExecuteAsync(
            """
            INSERT INTO replication_ops(op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at)
            VALUES('00000000000000000000000000000003', $deviceId, 5, '00000000000000000000000000000004', 'items', 'r', 'text', 'set', '"旧"', 1, '', '2026-08-11T10:00:00.000+08:00')
            """,
            ("$deviceId", deviceId));

        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("新"), "2026-08-11T10:01:00.000+08:00"));

        var ops = await ReadOpsAsync(database.Path);
        var local = ops.Single(op => op.Tbl == "items" && op.ItemId == "a");
        Assert.AreEqual(6L, local.OriginSeq, "预置的 origin_seq=5 不得复用。");
    }

    [TestMethod]
    public async Task Journal_OpIdsAreUniqueLowercaseHexAndDeviceIdMatches()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
            collector.AddRegister("items", "b", "text", "set", JsonSerializer.SerializeToElement("乙"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(2, ops.Select(op => op.OpId).Distinct().Count());
        foreach (var op in ops)
        {
            Assert.IsTrue(Regex.IsMatch(op.OpId, "^[0-9a-f]{32}$"), op.OpId);
            Assert.AreEqual(deviceId, op.OriginDeviceId);
            Assert.AreEqual(32, op.BatchId.Length);
        }
    }

    [TestMethod]
    public async Task Journal_BaseOpIdPointsAtPriorEffectiveOperation()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at));
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("乙"), at));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual("", ops[0].BaseOpId);
        Assert.AreEqual(ops[0].OpId, ops[1].BaseOpId);
    }

    [TestMethod]
    public async Task Journal_FieldVersionsPointAtEffectiveSetOpsOnly()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
            collector.AddTimelineAppend("a", at, "pc", "note", "事件", at);
            collector.AddRegister("items", "a", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
        });

        var versions = await ReadFieldVersionsAsync(database.Path);
        Assert.AreEqual(2, versions.Count);
        Assert.AreEqual(1, versions.Count(v => v.Field == "text"));
        Assert.AreEqual(1, versions.Count(v => v.Field == "status"));
        Assert.AreEqual(0, versions.Count(v => v.Field == "$event"), "timeline append 不得写 field_versions。");
        var ops = await ReadOpsAsync(database.Path);
        var append = ops.Single(op => op.Kind == "append");
        Assert.IsFalse(versions.Any(v => v.OpId == append.OpId));
        Assert.AreEqual(deviceId, versions[0].OriginDeviceId);
    }

    [TestMethod]
    public async Task Journal_JsonArraysAndObjectsAreNotDoubleEncoded()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "tags", "set", JsonSerializer.SerializeToElement(new[] { "一", "二" }), at);
            collector.AddRegister("progress_nodes", "n", "gantt", "set", JsonSerializer.SerializeToElement(new { x = 1 }), at);
            collector.AddRegister("items", "a", "needs_report", "set", JsonSerializer.SerializeToElement(1), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        var tags = ops.Single(op => op.Field == "tags");
        using var tagsDoc = JsonDocument.Parse(tags.ValueJson);
        Assert.AreEqual(JsonValueKind.Array, tagsDoc.RootElement.ValueKind);
        Assert.AreEqual(2, tagsDoc.RootElement.GetArrayLength());
        var gantt = ops.Single(op => op.Field == "gantt");
        using var ganttDoc = JsonDocument.Parse(gantt.ValueJson);
        Assert.AreEqual(JsonValueKind.Object, ganttDoc.RootElement.ValueKind);
        var needs = ops.Single(op => op.Field == "needs_report");
        Assert.AreEqual("1", needs.ValueJson, "整数必须落 JSON number。");
    }

    [TestMethod]
    public async Task Journal_EmptyCollectorCreatesNoBatchOrVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var metaCount = await database.GetCountAsync("meta");

        await FlushInOwnTransactionAsync(database.Path, _ => { });

        Assert.AreEqual(0, (await ReadOpsAsync(database.Path)).Count);
        Assert.AreEqual(0, (await ReadFieldVersionsAsync(database.Path)).Count);
        Assert.AreEqual(metaCount, await database.GetCountAsync("meta"));
    }

    [TestMethod]
    public async Task Journal_RepeatedRegisterWritesCoalesceToFinalValue()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("初"), at);
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("终"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1, ops.Count, "同 (tbl,item_id,field) 的 set 必须合并。");
        using var finalDoc = JsonDocument.Parse(ops[0].ValueJson);
        Assert.AreEqual("终", finalDoc.RootElement.GetString());
    }

    [TestMethod]
    public async Task Journal_CoalescedValueEqualToPreTransactionValueEmitsNothing()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at));
        var afterFirst = await ReadOpsAsync(database.Path);

        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
            collector.AddRegister("items", "a", "status", "set", JsonSerializer.SerializeToElement("跟进中"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(afterFirst.Count + 1, ops.Count, "与事务前有效值相等的 set 是 no-op，不产操作。");
        Assert.AreEqual("status", ops[^1].Field);
    }

    [TestMethod]
    public async Task Journal_FailureInReplicationWritesRollsBackBusinessAndAudit()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER fail_replication_ops
            BEFORE INSERT ON replication_ops
            WHEN NEW.tbl='items'
            BEGIN SELECT RAISE(ABORT, 'injected'); END
            """);

        await Assert.ThrowsExceptionAsync<SqliteException>(async () =>
        {
            await new SiteWindowsCoreFactory().OpenWriter(database.Path).CreateAsync(new ItemDraft
            {
                ItemType = "task",
                Text = "应回滚",
            });
        });

        Assert.AreEqual(0L, await database.GetCountAsync("items"), "业务行必须一起回滚。");
        Assert.AreEqual(0L, await database.GetCountAsync("edit_log"), "审计必须一起回滚。");
        Assert.AreEqual(0L, await database.GetCountAsync("timeline"), "时间线必须一起回滚。");
        Assert.AreEqual(0L, await database.GetCountAsync("replication_ops"));
        Assert.AreEqual(0L, await database.GetCountAsync("replication_field_versions"));
    }

    // ─────────────────────────── items 与时间线（§2.3） ───────────────────────────

    [TestMethod]
    public async Task ItemCreate_EmitsEntitySetAndEveryReplicatedField()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "创建测试",
            DueAt = "2026-08-20",
            Priority = "督办",
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count());
        var entity = ops.Single(op => op.Field == "$entity");
        Assert.AreEqual("set", entity.Kind);
        using var entityDoc = JsonDocument.Parse(entity.ValueJson);
        Assert.AreEqual("active", entityDoc.RootElement.GetProperty("state").GetString());
        foreach (var field in ReplicatedItemFields)
        {
            Assert.AreEqual(1, ops.Count(op => op.ItemId == item.Id && op.Field == field), $"缺少字段 {field}。");
        }

        Assert.AreEqual(0, ops.Count(op => op.Field is "updated_at" or "sync_rev" or "due_updated_at" or "remind_updated_at" or "sj_last_status"));
        Assert.AreEqual(1, ops.Count(op => op.Kind == "append"), "创建时间线行也是 append。");
    }

    [TestMethod]
    public async Task ItemPatch_EmitsOnlyActualReplicatedChanges()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "原始" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        await writer.PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "跟进中",
            ["text"] = "追加文本",
        }));

        var ops = await ReadOpsAsync(database.Path);
        var patchOps = ops.Skip(opsAfterCreate.Count).ToList();
        CollectionAssert.AreEquivalent(
            new[] { "status", "canonical_status", "status_updated_at_ms", "updated_at_ms" },
            patchOps.Where(op => op.Kind == "set").Select(op => op.Field).ToList(),
            "text 追加不是字段 set；状态的 canonical projection 与毫秒 lifecycle 版本必须同批复制。");
        Assert.AreEqual(2, patchOps.Count(op => op.Kind == "append"), "status 变化与追加文本各一条时间线 append。");
        Assert.AreEqual(1, patchOps.Select(op => op.BatchId).Distinct().Count());
        Assert.AreEqual(0, patchOps.Count(op => op.Field is "updated_at" or "sync_rev"));
    }

    [TestMethod]
    public async Task ItemClose_KeepsClosureFieldsInOneBatch()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "issue", Text = "待闭环" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        await writer.CloseAsync(item.Id, "验收通过", CloseMode.Normal);

        var ops = await ReadOpsAsync(database.Path);
        var closeOps = ops.Skip(opsAfterCreate.Count).ToList();
        CollectionAssert.AreEquivalent(
            new[]
            {
                "status", "canonical_status", "status_updated_at_ms", "result", "closed_at", "closed_at_ms",
                "closed_by", "updated_at_ms",
            },
            closeOps.Where(op => op.Kind == "set").Select(op => op.Field).ToList());
        Assert.AreEqual(1, closeOps.Select(op => op.BatchId).Distinct().Count());
        Assert.AreEqual(1, closeOps.Select(op => op.LogicalVersion).Distinct().Count());
        using var statusDoc = JsonDocument.Parse(closeOps.Single(op => op.Field == "status").ValueJson);
        Assert.AreEqual("已闭环", statusDoc.RootElement.GetString());
    }

    [TestMethod]
    public async Task Promote_OneBatchForBothEntities()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "随手记" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        var result = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-25",
            RemindAt = "2026-08-20T09:00:00+08:00",
            Priority = "督办",
        });

        var ops = await ReadOpsAsync(database.Path);
        var promoteOps = ops.Skip(opsAfterCreate.Count).ToList();
        Assert.AreEqual(1, promoteOps.Select(op => op.BatchId).Distinct().Count(), "升格必须一个事务一个 batch。");
        Assert.AreEqual(1, promoteOps.Select(op => op.LogicalVersion).Distinct().Count());
        Assert.AreEqual(1, promoteOps.Count(op => op.ItemId == result.Task.Id && op.Field == "$entity"));
        Assert.AreEqual(1, promoteOps.Count(op => op.ItemId == note.Id && op.Field == "archived"));
        Assert.AreEqual("1", promoteOps.Single(op => op.ItemId == note.Id && op.Field == "archived").ValueJson);
    }

    [TestMethod]
    public async Task TimelineAppend_EventIdEqualsAppendOpIdAndIsQueryable()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "时间线" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        var entry = await writer.AppendTimelineAsync(item.Id, new TimelineAppendRequest("note", "手动追加"));

        var ops = await ReadOpsAsync(database.Path);
        var append = ops.Skip(opsAfterCreate.Count).Single();
        Assert.AreEqual("append", append.Kind);
        Assert.AreEqual(entry.EventId, append.OpId, "timeline.event_id 必须等于 append op_id。");
        Assert.IsTrue(Regex.IsMatch(entry.EventId, "^[0-9a-f]{32}$"));

        var timeline = await new SiteWindowsCoreFactory().OpenReadOnly(database.Path).GetTimelineAsync(item.Id);
        var stored = timeline.Single(entry2 => entry2.EventId == entry.EventId);
        Assert.AreEqual("手动追加", stored.Content);
    }

    [TestMethod]
    public async Task TimelineAppend_DuplicateEventIdIsRejectedByUniqueIndex()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "唯一性" });
        var entry = await writer.AppendTimelineAsync(item.Id, new TimelineAppendRequest("note", "第一条"));

        await Assert.ThrowsExceptionAsync<SqliteException>(() => database.ExecuteAsync(
            "INSERT INTO timeline(item_id, at, by_end, action, content, event_id) VALUES($i, $a, 'pc', 'note', '重复', $e)",
            ("$i", item.Id),
            ("$a", "2026-08-11T10:00:00.000+08:00"),
            ("$e", entry.EventId)));
    }

    [TestMethod]
    public async Task TimelineInsert_EmptyEventIdIsRejectedByTrigger()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('t1', 'task', 'x', '2026-08-11T10:00:00+08:00', '2026-08-11T10:00:00+08:00')");

        await Assert.ThrowsExceptionAsync<SqliteException>(() => database.ExecuteAsync(
            "INSERT INTO timeline(item_id, at, by_end, action, content, event_id) VALUES('t1', '2026-08-11T10:00:00.000+08:00', 'pc', 'note', '空ID', '')"));
    }

    // ─────────────────────────── phone 03 与日报（§2.3） ───────────────────────────

    [TestMethod]
    public async Task PhoneUplink_AcceptedChangesCreateShadowOperations()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        SetUplink(remote, """
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-11T10:00:00+08:00",
              "items": [{
                "id": "sj-new-1",
                "item_type": "task",
                "text": "手机新建",
                "status": "跟进中",
                "due_at": "2026-08-20",
                "due_updated_at": "2026-08-11T10:00:00+08:00"
              }],
              "recent_closed": []
            }
            """);

        await OpenSync(database, remote).IngestAsync();

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count());
        Assert.AreEqual(1, ops.Count(op => op.ItemId == "sj-new-1" && op.Field == "$entity"));
        Assert.AreEqual(1, ops.Count(op => op.ItemId == "sj-new-1" && op.Field == "text"));
        Assert.AreEqual(1, ops.Count(op => op.ItemId == "sj-new-1" && op.Field == "status"));
        Assert.AreEqual(0, ops.Count(op => op.Field == "sj_last_status"), "sj_last_status 记账不得产操作。");
    }

    [TestMethod]
    public async Task PhoneUplink_LastStatusOnlyWriteCreatesNoOperation()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "状态机" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        var remote = new FakeRemoteStore();
        SetUplink(remote, $$"""
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-11T11:00:00+08:00",
              "items": [{
                "id": "{{item.Id}}",
                "item_type": "task",
                "text": "状态机",
                "status": "跟进中",
                "due_at": "{{item.DueAt}}"
              }],
              "recent_closed": []
            }
            """);
        await OpenSync(database, remote).IngestAsync();

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(opsAfterCreate.Count, ops.Count, "无实际变化的重复上报不得产操作。");
    }

    [TestMethod]
    public async Task PhoneUplink_ActualStatusChangeCreatesOperation()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "状态机" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);

        var remote = new FakeRemoteStore();
        SetUplink(remote, $$"""
            {
              "schema_version": "1.0",
              "generated_at": "2026-08-11T11:00:00+08:00",
              "items": [{
                "id": "{{item.Id}}",
                "item_type": "task",
                "text": "状态机",
                "status": "已闭环",
                "result": "手机闭环"
              }],
              "recent_closed": []
            }
            """);
        await OpenSync(database, remote).IngestAsync();

        var ops = await ReadOpsAsync(database.Path);
        var closeOps = ops.Skip(opsAfterCreate.Count).ToList();
        Assert.IsTrue(closeOps.Any(op => op.Field == "status" && ParseString(op.ValueJson) == "已闭环"));
        Assert.IsTrue(closeOps.Any(op => op.Field == "result"));
        Assert.AreEqual(1, closeOps.Select(op => op.BatchId).Distinct().Count());
    }

    [TestMethod]
    public async Task DailyLog_UpsertJournalsOnlyActualFrozenFields()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var remote = new FakeRemoteStore();
        SetDaily(remote, "2026-08-11", "## 现场记录\n### 工作事项\n日报甲\n");
        var sync = OpenSync(database, remote);

        await sync.IngestAsync();
        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(5, ops.Count(op => op.Tbl == "daily_logs" && op.Kind == "set"));
        CollectionAssert.AreEquivalent(
            new[] { "$entity", "front", "sections", "src_mtime", "imported_at" },
            ops.Where(op => op.Tbl == "daily_logs").Select(op => op.Field).ToList());

        await sync.IngestAsync();
        ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(5, ops.Count(op => op.Tbl == "daily_logs" && op.Kind == "set"), "相同日报不得重复产操作。");
        Assert.AreEqual(1, ops.Count(op => op.Tbl == "daily_logs" && op.Field == "$entity"));
    }

    // ─────────────────────────── 周期规则（§2.3） ───────────────────────────

    [TestMethod]
    public async Task Recurrence_CrudEmitsFrozenFieldOperations()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);

        var created = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周期任务\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-17",
        });
        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1, ops.Count(op => op.ItemId == created.Id && op.Field == "$entity"));
        Assert.AreEqual(1, ops.Count(op => op.ItemId == created.Id && op.Field == "template"));
        Assert.AreEqual(1, ops.Count(op => op.ItemId == created.Id && op.Field == "rule"));

        await service.SetEnabledAsync(created.Id, false);
        ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual("0", ops.Last(op => op.ItemId == created.Id).ValueJson);

        await service.DeleteAsync(created.Id);
        ops = await ReadOpsAsync(database.Path);
        var deleteOp = ops.Last(op => op.ItemId == created.Id);
        Assert.AreEqual("delete", deleteOp.Kind);
        Assert.AreEqual("$entity", deleteOp.Field);
        Assert.AreEqual("null", deleteOp.ValueJson);
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"), "删除必须同事务写墓碑。");
    }

    [TestMethod]
    public async Task Recurrence_EffectiveShadowMatchesCommittedRowAfterCreateUpdateAndToggle()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var created = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周期任务\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-17",
        });
        await AssertRecurrenceShadowMatchesAsync(database.Path, created.Id);

        await Task.Delay(2);
        var beforeUpdate = await ReadOpsAsync(database.Path);
        var updated = await service.UpdateAsync(created.Id, new RecurrenceUpdate
        {
            Template = "{\"text\":\"更新周期任务\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-17",
        });
        var updateOps = (await ReadOpsAsync(database.Path)).Skip(beforeUpdate.Count).ToList();
        CollectionAssert.AreEquivalent(
            new[] { "template", "created_at" },
            updateOps.Select(op => op.Field).ToList(),
            "recurrence 普通更新只记录真正改变的冻结字段。");
        await AssertRecurrenceShadowMatchesAsync(database.Path, updated.Id);

        await Task.Delay(2);
        var beforeToggle = (await ReadOpsAsync(database.Path)).Count;
        await service.SetEnabledAsync(created.Id, false);
        var toggleOps = (await ReadOpsAsync(database.Path)).Skip(beforeToggle).ToList();
        CollectionAssert.AreEquivalent(
            new[] { "enabled", "created_at" },
            toggleOps.Select(op => op.Field).ToList(),
            "enabled 与同事务更新的 created_at 必须一起记账。");
        await AssertRecurrenceShadowMatchesAsync(database.Path, created.Id);
    }

    [TestMethod]
    public async Task Recurrence_UpdateOnLegacyRowEmitsOnlyActuallyChangedFields()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var created = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"旧周期\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-17",
        });
        await ClearShadowStateAsync(database);
        await Task.Delay(2);

        await service.UpdateAsync(created.Id, new RecurrenceUpdate
        {
            Template = "{\"text\":\"新周期\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-17",
        });

        CollectionAssert.AreEquivalent(
            new[] { "template", "created_at" },
            (await ReadOpsAsync(database.Path)).Select(op => op.Field).ToList());
    }

    [TestMethod]
    public async Task Recurrence_SettlementCreatesItemsAndTimelineInOneBatch()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"结算任务\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var result = await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T09:00:00+08:00"));

        Assert.AreEqual(1, result.GeneratedCount);
        var ops = await ReadOpsAsync(database.Path);
        var itemId = result.GeneratedItems[0].Id;
        var batches = ops.Where(op => op.ItemId == itemId).Select(op => op.BatchId).Distinct().ToList();
        Assert.AreEqual(1, batches.Count, "结算创建的 item/timeline 必须同批、不得重复记账。");
        Assert.AreEqual(1, ops.Count(op => op.ItemId == itemId && op.Field == "$entity"));
    }

    // ─────────────────────────── 进度节点与年度导入（§2.3） ───────────────────────────

    [TestMethod]
    public async Task ProgressNode_CrudEmitsFrozenFieldsAndExcludesLocks()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenProgressWriter(database);

        var node = await writer.AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "pn-1",
            Sequence = "1",
            Title = "节点",
            Status = "未开始",
        });
        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1, ops.Count(op => op.ItemId == "pn-1" && op.Field == "$entity"));
        Assert.AreEqual(0, ops.Count(op => op.Field is "updated_at" or "locked" or "locked_at" or "locked_by"));

        var before = ops.Count;
        await writer.UpdateNodeAsync("pn-1", new ProgressNodePatch { Status = "进行中" });
        ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(before + 1, ops.Count);
        Assert.AreEqual("status", ops[^1].Field);
        Assert.AreEqual(2L, ops[^1].LogicalVersion, "第二个事务必须分配更大的 logical_version。");

        await writer.DeleteNodeAsync("pn-1");
        ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual("delete", ops[^1].Kind);
        Assert.AreEqual("$entity", ops[^1].Field);
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task F3_Journal_PersistsEveryFrozenProgressNodeFieldAndRejectsUnknownField()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var fields = new[]
        {
            "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
            "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
            "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
            "gantt", "source", "plan_generation_id",
        };
        const string at = "2026-08-11T10:00:00.000+08:00";

        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            foreach (var field in fields)
            {
                var value = field switch
                {
                    "is_summary" or "is_leaf" or "needs_report" => JsonSerializer.SerializeToElement(1),
                    "gantt" or "source" => JsonSerializer.SerializeToElement(new { f3 = field }),
                    "plan_generation_id" => JsonSerializer.SerializeToElement("a0000000000000000000000000000001"),
                    _ => JsonSerializer.SerializeToElement("f3-" + field),
                };
                collector.AddRegister("progress_nodes", "f3-node", field, "set", value, at);
            }
        });

        var persisted = (await ReadOpsAsync(database.Path))
            .Where(op => op.Tbl == "progress_nodes" && op.ItemId == "f3-node")
            .Select(op => op.Field)
            .ToArray();
        CollectionAssert.AreEquivalent(fields, persisted, "Journal 必须逐个持久化 21 个冻结字段。");

        var rejected = new ReplicationCollector();
        Assert.ThrowsException<ArgumentException>(() =>
            rejected.AddRegister(
                "progress_nodes",
                "f3-node",
                "unknown_f3_field",
                "set",
                JsonSerializer.SerializeToElement("x"),
                at));
        Assert.AreEqual(0, rejected.Mutations.Count, "未知字段不得留下 journal mutation。");
    }

    [TestMethod]
    public async Task ProgressImport_JournalsCompleteGenerationBatchWithMarker()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenProgressWriter(database);
        await writer.AddLocalNodeAsync(new ProgressNodeDraft { Id = "old-1", Sequence = "1", Title = "将被移除" });
        var opsAfterNode = await ReadOpsAsync(database.Path);
        var import = OpenImport(database);

        var result = await import.ImportYearlyPlanAsync(await WritePlanAsync("""
            [
              {"id": "new-1", "sequence": "2", "title": "新节点"}
            ]
            """));

        Assert.AreEqual(1, result.Loaded);
        var ops = await ReadOpsAsync(database.Path);
        var importOps = ops.Skip(opsAfterNode.Count).ToList();
        Assert.AreEqual(1, importOps.Count(op => op.Kind == "replace_generation"), "CR-034 年度导入必须发 1 个 replace_generation marker。");
        Assert.AreEqual(1, importOps.Count(op => op.ItemId == "new-1" && op.Field == "$entity"));
        Assert.AreEqual(21, importOps.Count(op => op.ItemId == "new-1" && op.Field != "$entity"), "每个 incoming 节点必须恰好 21 个 set 字段。");
        Assert.AreEqual(1, importOps.Count(op => op.ItemId == "old-1" && op.Field == "$entity" && op.Kind == "delete"));
        Assert.AreEqual(1 + 22 + 1, importOps.Count, "完整 batch = 1 marker + N*22 + removedDeletes。");
        Assert.AreEqual(1, importOps.Select(op => op.BatchId).Distinct().Count(), "年度导入必须是单批。");
    }

    [TestMethod]
    public async Task ProgressImport_UnchangedLegacySurvivorStillEmitsCompleteBatch()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var node = await OpenProgressWriter(database).AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "legacy-survivor",
            Sequence = "1",
            Title = "未变化节点",
            Status = "进行中",
            IsLeaf = 1,
            NeedsReport = 1,
            Gantt = "{\"percent\":25}",
            Source = "{\"kind\":\"mpp\"}",
        });
        await ClearShadowStateAsync(database);

        await OpenImport(database).ImportYearlyPlanAsync(
            await WritePlanAsync(JsonSerializer.Serialize(new[] { node })));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1 + 22, ops.Count,
            "CR-034：重复导入相同内容仍必须发出完整 batch（1 marker + 22 ops），不得被 no-op 过滤。");
        Assert.AreEqual(1, ops.Count(op => op.Kind == "replace_generation"));
        Assert.AreEqual(22, ops.Count(op => op.ItemId == "legacy-survivor"), "保留节点必须 $entity + 21 set 全量发出。");
    }

    [TestMethod]
    public async Task ProgressImport_SurvivingLegacyNodeEmitsCompleteBatchWithNewValues()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var node = await OpenProgressWriter(database).AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "legacy-changed",
            Sequence = "1",
            Title = "旧标题",
            Status = "进行中",
            IsSummary = 1,
            Gantt = "{\"percent\":25}",
            Source = "{\"kind\":\"mpp\"}",
        });
        await ClearShadowStateAsync(database);

        await OpenImport(database).ImportYearlyPlanAsync(
            await WritePlanAsync(JsonSerializer.Serialize(new[] { node with { Title = "新标题" } })));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(1 + 22, ops.Count, "CR-034：年度导入是完整 replace，必须发完整 batch。");
        var titleOp = ops.Single(op => op.ItemId == "legacy-changed" && op.Field == "title");
        Assert.AreEqual("新标题", ParseString(titleOp.ValueJson));
    }

    // ─────────────────────────── v1 对端合并（§2.3） ───────────────────────────

    [TestMethod]
    public async Task PeerMerge_AppliedChangesCreateShadowOpsButSkippedDoNot()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "对拍" });
        var opsAfterCreate = await ReadOpsAsync(database.Path);
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2026-08-11T10:00:00+08:00",
                SyncRevWatermark = 1,
                Items =
                [
                    new SiteItem { Id = item.Id, ItemType = "task", Text = "对端新正文", CreatedAt = item.CreatedAt, UpdatedAt = "2030-01-01T10:30:00+08:00", Status = "跟进中" },
                ],
            }),
            DateTimeOffset.Parse("2030-01-01T11:00:00+08:00"));

        var ops = await ReadOpsAsync(database.Path);
        var mergeOps = ops.Skip(opsAfterCreate.Count).ToList();
        Assert.IsTrue(mergeOps.Any(op => op.Field == "text" && ParseString(op.ValueJson) == "对端新正文"));
        Assert.AreEqual(1, mergeOps.Select(op => op.BatchId).Distinct().Count());

        var before = ops.Count;
        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2026-08-11T10:00:00+08:00",
                SyncRevWatermark = 1,
                Items =
                [
                    new SiteItem { Id = item.Id, ItemType = "task", Text = "对端新正文", CreatedAt = item.CreatedAt, UpdatedAt = "2030-01-01T10:30:00+08:00", Status = "跟进中" },
                ],
            }),
            DateTimeOffset.Parse("2030-01-01T11:00:00+08:00"));
        Assert.AreEqual(before, (await ReadOpsAsync(database.Path)).Count, "游标跳过不得产操作。");
    }

    [TestMethod]
    public async Task PeerMerge_ItemTombstoneUsesEntityDeleteAndNewerRowRestoresEntity()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft { ItemType = "task", Text = "待删除" });
        var beforeDelete = (await ReadOpsAsync(database.Path)).Count;
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2030-01-01T10:00:00+08:00",
                SyncRevWatermark = 1,
                Tombstones =
                [
                    new TombstoneEntry
                    {
                        Id = item.Id,
                        Table = "items",
                        DeletedAt = "2030-01-01T10:00:00+08:00",
                        ByDevice = "pc-other123",
                    },
                ],
            }),
            DateTimeOffset.Parse("2030-01-01T11:00:00+08:00"));

        var deleteOps = (await ReadOpsAsync(database.Path)).Skip(beforeDelete).Where(op => op.ItemId == item.Id).ToList();
        Assert.AreEqual(1, deleteOps.Count);
        Assert.AreEqual("$entity", deleteOps[0].Field);
        Assert.AreEqual("delete", deleteOps[0].Kind);
        Assert.AreEqual("null", deleteOps[0].ValueJson);
        Assert.AreEqual(1L, await ScalarLongAsync(database.Path, $"SELECT archived FROM items WHERE id='{item.Id}'"));

        var beforeRestore = (await ReadOpsAsync(database.Path)).Count;
        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2030-01-02T10:00:00+08:00",
                SyncRevWatermark = 2,
                Items =
                [
                    item with
                    {
                        Text = "已恢复",
                        Archived = 0,
                        UpdatedAt = "2030-01-02T10:00:00+08:00",
                        SyncRev = item.SyncRev + 1,
                    },
                ],
            }),
            DateTimeOffset.Parse("2030-01-02T11:00:00+08:00"));

        var restoreOps = (await ReadOpsAsync(database.Path)).Skip(beforeRestore).Where(op => op.ItemId == item.Id).ToList();
        Assert.AreEqual(1, restoreOps.Count(op => op.Field == "$entity" && op.Kind == "set"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, $"SELECT COUNT(*) FROM tombstones WHERE tbl='items' AND id='{item.Id}'"));
        Assert.AreEqual(0L, await ScalarLongAsync(database.Path, $"SELECT archived FROM items WHERE id='{item.Id}'"));
    }

    [TestMethod]
    public async Task PeerMerge_OrdinaryWholeRowUpdatesEmitOnlyChangedFrozenFields()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var recurrence = await OpenRecurrences(database).CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"旧周期\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-17",
        });
        var progress = await OpenProgressWriter(database).AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "peer-progress",
            Sequence = "1",
            Title = "节点",
            Status = "未开始",
        });
        await ClearShadowStateAsync(database);
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2030-01-01T10:00:00+08:00",
                SyncRevWatermark = 1,
                Recurrences =
                [
                    recurrence with
                    {
                        Template = "{\"text\":\"新周期\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
                        CreatedAt = "2030-01-01T10:00:00+08:00",
                    },
                ],
                ProgressNodes =
                [
                    progress with
                    {
                        Status = "进行中",
                        UpdatedAt = "2030-01-01T10:00:00+08:00",
                    },
                ],
            }),
            DateTimeOffset.Parse("2030-01-01T11:00:00+08:00"));

        var ops = await ReadOpsAsync(database.Path);
        CollectionAssert.AreEquivalent(
            new[] { "template", "created_at" },
            ops.Where(op => op.ItemId == recurrence.Id).Select(op => op.Field).ToList());
        CollectionAssert.AreEquivalent(
            new[] { "status" },
            ops.Where(op => op.ItemId == progress.Id).Select(op => op.Field).ToList());
        Assert.AreEqual(0, ops.Count(op => op.Field == "$entity"), "普通 whole-row update 不得改实体寄存器。");

        var beforeLosing = ops.Count;
        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2029-01-01T10:00:00+08:00",
                SyncRevWatermark = 2,
                Recurrences = [recurrence],
                ProgressNodes = [progress],
            }),
            DateTimeOffset.Parse("2030-01-01T12:00:00+08:00"));
        Assert.AreEqual(beforeLosing, (await ReadOpsAsync(database.Path)).Count,
            "输给本机值的 v1 whole-row 不得产 shadow 操作。");
    }

    [TestMethod]
    public async Task PeerMerge_DailyLogCreateHasEntityRegisterAndUpdateHasOnlyChangedFields()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        var created = new DailyLog
        {
            Date = "2030-01-01",
            Front = "{}",
            Sections = "[]",
            SourceModifiedTime = 1,
            ImportedAt = "2030-01-01T10:00:00+08:00",
        };

        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = created.ImportedAt,
                SyncRevWatermark = 1,
                DailyLogs = [created],
            }),
            DateTimeOffset.Parse("2030-01-01T11:00:00+08:00"));
        var ops = await ReadOpsAsync(database.Path);
        CollectionAssert.AreEquivalent(
            new[] { "$entity", "front", "sections", "src_mtime", "imported_at" },
            ops.Where(op => op.ItemId == created.Date).Select(op => op.Field).ToList());

        await ClearShadowStateAsync(database);
        var beforeUpdate = 0;
        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2030-01-02T10:00:00+08:00",
                SyncRevWatermark = 2,
                DailyLogs =
                [
                    created with
                    {
                        Front = "{\"weather\":\"sunny\"}",
                        ImportedAt = "2030-01-02T10:00:00+08:00",
                    },
                ],
            }),
            DateTimeOffset.Parse("2030-01-02T11:00:00+08:00"));
        var updateOps = (await ReadOpsAsync(database.Path)).Skip(beforeUpdate).ToList();
        CollectionAssert.AreEquivalent(
            new[] { "front", "imported_at" },
            updateOps.Select(op => op.Field).ToList());
        Assert.AreEqual(0, updateOps.Count(op => op.Field == "$entity"));
    }

    [TestMethod]
    public async Task PeerMerge_TimelineTupleGetsEventIdAndV1JsonStaysFreeOfIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "时间线对拍" });
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await merge.MergePeerStateAsync(
            JsonSerializer.Serialize(new PeerEndpointState
            {
                DeviceId = "pc-other123",
                GeneratedAt = "2026-08-11T10:00:00+08:00",
                SyncRevWatermark = 1,
                Timeline =
                [
                    new TimelineEntry { ItemId = item.Id, At = "2026-08-11T10:05:00+08:00", ByEnd = "pc-other123", Action = "note", Content = "对端事件" },
                ],
            }),
            DateTimeOffset.Parse("2026-08-11T11:00:00+08:00"));

        var ops = await ReadOpsAsync(database.Path);
        var append = ops.Single(op => op.Kind == "append" && op.ItemId == item.Id && op.Field == "$event"
            && JsonDocument.Parse(op.ValueJson).RootElement.GetProperty("content").GetString() == "对端事件");
        var timeline = await new SiteWindowsCoreFactory().OpenReadOnly(database.Path).GetTimelineAsync(item.Id);
        var stored = timeline.Single(entry => entry.Action == "note" && entry.Content == "对端事件");
        Assert.AreEqual(append.OpId, stored.EventId);

        var exported = await new SiteWindowsCoreFactory().OpenPeerReplicationService(database.Path)
            .ExportEndpointStateAsync("2026-08-11T11:00:00+08:00");
        using var document = JsonDocument.Parse(exported);
        foreach (var entry in document.RootElement.GetProperty("timeline").EnumerateArray())
        {
            Assert.IsFalse(entry.TryGetProperty("event_id", out _), "v1 JSON 不得出现 event_id。");
        }

        Assert.AreEqual("1.0", document.RootElement.GetProperty("schema_version").GetString());
    }

    // ─────────────────────────── CR-034 阶段 B 红灯：marker 收集与 journal 落盘 ───────────────────────────

    private const string FirstGeneration = "e0000000000000000000000000000005";

    [TestMethod]
    public async Task Journal_PlanGenerationMarker_SharesTransactionIdentityAndWritesFieldVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var deviceId = await database.GetMetaAsync("device_id");
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddPlanGenerationReplacement(FirstGeneration, ["n2", "n1"], at);
            collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("节点一"), at);
            collector.AddRegister("progress_nodes", "n2", "title", "set", JsonSerializer.SerializeToElement("节点二"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(3, ops.Count);
        var marker = ops.Single(op => op.Kind == "replace_generation");
        Assert.AreEqual("progress_nodes", marker.Tbl);
        Assert.AreEqual("$plan", marker.ItemId);
        Assert.AreEqual("$generation", marker.Field);
        Assert.AreEqual(deviceId, marker.OriginDeviceId);
        Assert.AreEqual("", marker.BaseOpId, "首代 marker base_op_id 必须为空。");

        using (var doc = JsonDocument.Parse(marker.ValueJson))
        {
            Assert.AreEqual(FirstGeneration, doc.RootElement.GetProperty("plan_generation_id").GetString());
            CollectionAssert.AreEqual(
                new[] { "n1", "n2" },
                doc.RootElement.GetProperty("node_ids").EnumerateArray().Select(id => id.GetString()!).ToArray(),
                "node_ids 必须按 ordinal 排序后发出，保证确定性 JSON。");
        }

        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count(), "marker 与节点 ops 必须共用 batch_id。");
        Assert.AreEqual(1, ops.Select(op => op.LogicalVersion).Distinct().Count(), "marker 与节点 ops 必须共用 logical_version。");
        Assert.AreEqual(1, ops.Select(op => op.CreatedAt).Distinct().Count(), "marker 与节点 ops 必须共用 created_at。");
        Assert.AreEqual(1L, ops[0].OriginSeq, "marker 按 ordinal 排序后必须第一个分配 origin_seq。");
        CollectionAssert.AreEqual(
            Enumerable.Range(1, 3).Select(value => (long)value).ToList(),
            ops.Select(op => op.OriginSeq).ToList(),
            "marker 与节点 ops 的 origin/relay seq 必须连续且 ordinal。");

        var versions = await ReadFieldVersionsAsync(database.Path);
        var markerVersion = versions.Single(v => v.Field == "$generation");
        Assert.AreEqual("progress_nodes", markerVersion.Tbl);
        Assert.AreEqual("$plan", markerVersion.ItemId);
        Assert.AreEqual(marker.OpId, markerVersion.OpId, "field_versions(progress_nodes,$plan,$generation) 必须指向 marker。");
        Assert.AreEqual(2, versions.Count(v => v.Field == "title"));
    }

    [TestMethod]
    public async Task Journal_SecondGenerationMarker_BaseChainsToFirstMarker()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at));
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddPlanGenerationReplacement("f0000000000000000000000000000006", ["n2"], at));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(2, ops.Count);
        Assert.AreEqual("", ops[0].BaseOpId, "首代 marker base 必须为空。");
        Assert.AreEqual(ops[0].OpId, ops[1].BaseOpId, "第二代 marker base 必须指向 flush 前有效上一 marker。");
    }

    [TestMethod]
    public async Task Journal_EmptyPlanMarker_IsLegal()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddPlanGenerationReplacement(FirstGeneration, [], at));

        var ops = await ReadOpsAsync(database.Path);
        var marker = ops.Single();
        using var doc = JsonDocument.Parse(marker.ValueJson);
        Assert.AreEqual(0, doc.RootElement.GetProperty("node_ids").GetArrayLength(), "空计划 marker 必须 node_ids=[]。");
    }

    [TestMethod]
    public void Collector_AddPlanGenerationReplacement_RejectsDuplicateOrIllegalInput()
    {
        var at = "2026-08-11T10:00:00.000+08:00";

        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration, ["n1", "n1"], at), "重复 node id");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement("E0000000000000000000000000000005", [], at), "大写 generation");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement("abc", [], at), "短 generation");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement("", [], at), "空 generation");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration, ["$n1"], at), "$ 前缀 node id");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration, [""], at), "空 node id");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration, [new string('中', 50)], at), "UTF-8 超 128 字节 node id");

        var collector = new ReplicationCollector();
        collector.AddPlanGenerationReplacement(FirstGeneration, [], at);
        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddPlanGenerationReplacement("f0000000000000000000000000000006", [], at), "双 marker");
    }

    [TestMethod]
    public void Collector_AddPlanGenerationReplacement_RejectsTrailingNewlineGeneration()
    {
        var at = "2026-08-11T10:00:00.000+08:00";
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration + "\n", [], at), "尾随 LF");
        Assert.ThrowsException<ArgumentException>(() =>
            new ReplicationCollector().AddPlanGenerationReplacement(FirstGeneration + "\r\n", [], at), "尾随 CRLF");
    }

    [TestMethod]
    public void Collector_AddRegister_RejectsPlanItemIdInAnyTable()
    {
        var at = "2026-08-11T10:00:00.000+08:00";
        var collector = new ReplicationCollector();

        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddRegister("progress_nodes", "$plan", "title", "set", JsonSerializer.SerializeToElement("x"), at), "$plan 普通字段");
        Assert.AreEqual(0, collector.Mutations.Count, "被拒的 AddRegister 不得留下 mutation。");

        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddRegister("items", "$plan", "text", "set", JsonSerializer.SerializeToElement("x"), at), "其他表 $plan item");
        Assert.AreEqual(0, collector.Mutations.Count, "被拒的 AddRegister 不得留下 mutation。");
    }

    [TestMethod]
    public void Collector_AfterMarker_RejectsNonProgressNodesRegistersAndTimeline()
    {
        var at = "2026-08-11T10:00:00.000+08:00";
        var collector = new ReplicationCollector();
        collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
        var before = collector.Mutations.ToList();

        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddRegister("items", "i", "text", "set", JsonSerializer.SerializeToElement("x"), at), "marker 后 items register");
        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddTimelineAppend("i", at, "pc", "note", "x", at), "marker 后 timeline append");
        CollectionAssert.AreEqual(before, collector.Mutations.ToList(), "失败调用前后 mutations 必须逐项相等。");

        collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("节点"), at);
        Assert.AreEqual(2, collector.Mutations.Count, "marker + 普通 progress_nodes 节点寄存器必须允许（阶段 C 使用该组合）。");
    }

    [TestMethod]
    public void Collector_AddPlanGenerationReplacement_RejectsMixedExistingMutations()
    {
        var at = "2026-08-11T10:00:00.000+08:00";

        // 顺序 1：items 先，marker 后——拒绝且不留 marker。
        var itemsFirst = new ReplicationCollector();
        itemsFirst.AddRegister("items", "i", "text", "set", JsonSerializer.SerializeToElement("x"), at);
        var beforeItems = itemsFirst.Mutations.ToList();
        Assert.ThrowsException<ArgumentException>(() =>
            itemsFirst.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at), "items 先 marker 后");
        CollectionAssert.AreEqual(beforeItems, itemsFirst.Mutations.ToList(), "失败调用前后 mutations 必须逐项相等。");
        Assert.AreEqual(0, itemsFirst.Mutations.Count(m => m.Kind == "replace_generation"), "不得留下 marker。");

        // 顺序 1：timeline 先，marker 后——拒绝。
        var timelineFirst = new ReplicationCollector();
        timelineFirst.AddTimelineAppend("i", at, "pc", "note", "x", at);
        Assert.ThrowsException<ArgumentException>(() =>
            timelineFirst.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at), "timeline 先 marker 后");

        // 普通 progress_nodes 节点寄存器先，marker 后——允许组成完整 batch。
        var nodeFirst = new ReplicationCollector();
        nodeFirst.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("节点"), at);
        nodeFirst.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
        Assert.AreEqual(2, nodeFirst.Mutations.Count, "marker + 普通 progress_nodes 节点寄存器必须允许。");
        Assert.AreEqual(1, nodeFirst.Mutations.Count(m => m.Kind == "replace_generation"));
    }

    [TestMethod]
    public void Collector_AddRegister_RejectsGenerationRegisterInAnyOrder()
    {
        var at = "2026-08-11T10:00:00.000+08:00";

        // 先通用调用再 marker：通用调用必须立即抛，不留下任何 mutation。
        var genericFirst = new ReplicationCollector();
        Assert.ThrowsException<ArgumentException>(() =>
            genericFirst.AddRegister("progress_nodes", "$plan", "$generation", "set", JsonSerializer.SerializeToElement(FirstGeneration), at));
        Assert.AreEqual(0, genericFirst.Mutations.Count, "被拒的 AddRegister 不得留下半条 mutation。");
        genericFirst.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
        Assert.AreEqual(1, genericFirst.Mutations.Count);
        Assert.AreEqual("replace_generation", genericFirst.Mutations[0].Kind, "只允许 marker 生成 $generation 寄存器。");

        // 先 marker 再通用 $generation/set：通用调用抛，marker 保留，不得生成同寄存器污染。
        var markerFirst = new ReplicationCollector();
        markerFirst.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
        Assert.ThrowsException<ArgumentException>(() =>
            markerFirst.AddRegister("progress_nodes", "$plan", "$generation", "set", JsonSerializer.SerializeToElement(FirstGeneration), at));
        Assert.AreEqual(1, markerFirst.Mutations.Count);
        Assert.AreEqual(0, markerFirst.Mutations.Count(m => m.Kind == "set"), "$generation 不得出现普通 set。");
    }

    [TestMethod]
    public async Task Journal_ForcePersist_OverridesSameValueNoOpFilter()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at));
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at, forcePersist: true));

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(2, ops.Count, "forcePersist=true 必须覆盖同值 no-op 过滤。");
        Assert.AreEqual(1L, ops[0].LogicalVersion);
        Assert.AreEqual(2L, ops[1].LogicalVersion);
        Assert.AreEqual(ops[0].OpId, ops[1].BaseOpId, "强制落盘 op 仍沿既有 base 链。");
    }

    [TestMethod]
    public async Task Journal_ForcePersist_CoalesceKeepsLogicalOr()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at));
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            // 先 forcePersist=true 再普通 false：合并后必须保持 true（逻辑 OR）。
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at, forcePersist: true);
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement("甲"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(2, ops.Count, "同寄存器合并后 ForcePersist 必须逻辑 OR，不能被后一次 false 清除。");
        using var doc = JsonDocument.Parse(ops[1].ValueJson);
        Assert.AreEqual("甲", doc.RootElement.GetString());
    }

    [TestMethod]
    public void Collector_AfterMarker_RejectsDollarOrOversizeNodeItem()
    {
        var at = "2026-08-11T10:00:00.000+08:00";
        var collector = new ReplicationCollector();
        collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
        var before = collector.Mutations.ToList();

        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddRegister("progress_nodes", "$ghost", "title", "set", JsonSerializer.SerializeToElement("x"), at), "marker 后 $ 前缀 item");
        Assert.ThrowsException<ArgumentException>(() =>
            collector.AddRegister("progress_nodes", new string('n', 129), "title", "set", JsonSerializer.SerializeToElement("x"), at), "marker 后超长 item");
        CollectionAssert.AreEqual(before, collector.Mutations.ToList(), "失败调用不得留下 mutation。");
    }

    [TestMethod]
    public void Collector_AddPlanGenerationReplacement_RejectsExistingDollarOrOversizeNodeMutations()
    {
        var at = "2026-08-11T10:00:00.000+08:00";

        var dollar = new ReplicationCollector();
        dollar.AddRegister("progress_nodes", "$ghost", "title", "set", JsonSerializer.SerializeToElement("x"), at);
        var beforeDollar = dollar.Mutations.ToList();
        Assert.ThrowsException<ArgumentException>(() =>
            dollar.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at), "已有 $ 前缀 mutation 时 marker 拒绝");
        CollectionAssert.AreEqual(beforeDollar, dollar.Mutations.ToList(), "失败调用不得留下 marker。");
        Assert.AreEqual(0, dollar.Mutations.Count(m => m.Kind == "replace_generation"));

        var oversize = new ReplicationCollector();
        oversize.AddRegister("progress_nodes", new string('n', 129), "title", "set", JsonSerializer.SerializeToElement("x"), at);
        Assert.ThrowsException<ArgumentException>(() =>
            oversize.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at), "已有超长 mutation 时 marker 拒绝");
        Assert.AreEqual(0, oversize.Mutations.Count(m => m.Kind == "replace_generation"));
    }

    [TestMethod]
    public async Task Journal_NoOpFilteredOversizeMutation_NotCountedInDefensiveLimits()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        // 预置历史同值但单 value >1MiB 的 op/FV：collector 同值 no-op + 一个小变化。
        // 若按原始 mutations 预检会因 1MiB 误拒；按实际 persisted 只落小变化并成功。
        var big = new string('a', 1_200_000);
        var bigValueJson = JsonSerializer.Serialize(big);
        await database.ExecuteAsync(
            """
            INSERT INTO replication_ops(op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at)
            VALUES('00000000000000000000000000000001', 'pc-remote', 1, '00000000000000000000000000000002', 'items', 'a', 'text', 'set', $bigValue, 1, '', '2026-08-11T10:00:00.000+08:00');
            INSERT INTO replication_field_versions(tbl, item_id, field, logical_version, origin_device_id, op_id)
            VALUES('items', 'a', 'text', 1, 'pc-remote', '00000000000000000000000000000001')
            """,
            ("$bigValue", bigValueJson));
        var at = "2026-08-11T10:00:00.000+08:00";

        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddRegister("items", "a", "text", "set", JsonSerializer.SerializeToElement(big), at);
            collector.AddRegister("items", "b", "text", "set", JsonSerializer.SerializeToElement("小变化"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(2, ops.Count, "被过滤的超大值不得计入实际 batch 限制。");
        Assert.AreEqual("b", ops[1].ItemId, "只新增小变化 op。");
        Assert.AreEqual("a", ops[0].ItemId, "历史超大 op 不得重发（同值 no-op 过滤）。");
    }

    [TestMethod]
    public async Task Journal_MarkerBatchCreatedAtMismatch_ThrowsAndRollsBack()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var opsBefore = await ReadOpsAsync(database.Path);
        var versionsBefore = await ReadFieldVersionsAsync(database.Path);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], "2026-08-11T10:00:00.000+08:00");
            collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("节点一"), "2026-08-11T10:01:00.000+08:00");
        }));

        CollectionAssert.AreEqual(opsBefore, await ReadOpsAsync(database.Path), "marker batch 时间不一致必须零写入。");
        CollectionAssert.AreEqual(versionsBefore, await ReadFieldVersionsAsync(database.Path), "marker batch 时间不一致必须零 FV 写入。");
    }

    [TestMethod]
    public async Task Journal_NoOpFilteringUnchanged_WhenMarkerPresent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var at = "2026-08-11T10:00:00.000+08:00";
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
            collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("甲"), at);
        });
        await FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddPlanGenerationReplacement("f0000000000000000000000000000006", ["n1"], at);
            collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("甲"), at);
        });

        var ops = await ReadOpsAsync(database.Path);
        Assert.AreEqual(3, ops.Count, "同值 title set 必须继续被 no-op 过滤，marker 恒落盘。");
        Assert.AreEqual(1, ops.Count(op => op.Field == "title"), "普通 set/delete no-op 过滤保持不变。");
        Assert.AreEqual(2, ops.Count(op => op.Kind == "replace_generation"));
        CollectionAssert.AreEqual(
            Enumerable.Range(1, 3).Select(value => (long)value).ToList(),
            ops.Select(op => op.OriginSeq).ToList(),
            "no-op 过滤不得消耗本地 origin_seq。");
    }

    [TestMethod]
    public async Task Journal_MarkerFlushFailure_RollsBackWholeTransaction()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER trg_block_marker
            BEFORE INSERT ON replication_ops
            WHEN NEW.kind='replace_generation'
            BEGIN
              SELECT RAISE(ABORT, 'blocked');
            END
            """);
        var at = "2026-08-11T10:00:00.000+08:00";

        await Assert.ThrowsExceptionAsync<SqliteException>(() => FlushInOwnTransactionAsync(database.Path, collector =>
        {
            collector.AddPlanGenerationReplacement(FirstGeneration, ["n1"], at);
            collector.AddRegister("progress_nodes", "n1", "title", "set", JsonSerializer.SerializeToElement("甲"), at);
        }));

        Assert.AreEqual(0, (await ReadOpsAsync(database.Path)).Count, "marker 落盘失败必须整体回滚。");
        Assert.AreEqual(0, (await ReadFieldVersionsAsync(database.Path)).Count, "marker 落盘失败必须整体回滚 FV。");
    }

    // ─────────────────────────── 助手 ───────────────────────────

    private static readonly string[] ReplicatedItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<TemporaryV11Database> CreateLegacyDatabaseAsync()
    {
        return await TemporaryV11Database.CreateAsync(includeSample: false);
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static IProgressNodeWriter OpenProgressWriter(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path);

    private static IProgressImportService OpenImport(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressImportService(database.Path);

    private static IRecurrenceService OpenRecurrences(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);

    private static ISyncService OpenSync(TemporaryV11Database database, FakeRemoteStore remote) =>
        new SiteWindowsCoreFactory().CreateSyncService(database.Path, remote, new SyncOptions());

    private static void SetUplink(FakeRemoteStore remote, string json) =>
        remote.SetText("/工地记录/待办/上行.json", json);

    private static void SetDaily(FakeRemoteStore remote, string date, string markdown) =>
        remote.SetDaily(date, markdown);

    private static async Task<string> WritePlanAsync(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "SiteWindows.Core.Tests", $"plan-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, json);
        return path;
    }

    private sealed class FakeRemoteStore : IRemoteStore
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private readonly List<RemoteEntry> _directories = [];

        public bool IsWritable => false;

        public void SetText(string path, string content) => _files[path] = content;

        public void SetDaily(string date, string markdown)
        {
            _files[$"/工地记录/{date}/{date}.md"] = markdown;
            _directories.Add(new RemoteEntry($"/工地记录/{date}/", IsDirectory: true, null));
        }

        public Task<RemoteFile?> GetAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(_files.TryGetValue(path, out var content)
                ? new RemoteFile(path, System.Text.Encoding.UTF8.GetBytes(content), null)
                : null);

        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
        {
            var root = path.TrimEnd('/');
            return Task.FromResult<IReadOnlyList<RemoteEntry>>(
                _directories
                    .Where(entry => entry.Path.StartsWith(root + "/", StringComparison.Ordinal))
                    .ToArray());
        }

        public Task PutAsync(string path, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private static string ParseString(string valueJson)
    {
        using var document = JsonDocument.Parse(valueJson);
        return document.RootElement.GetString() ?? "";
    }

    private static async Task ClearShadowStateAsync(TemporaryV11Database database)
    {
        await database.ExecuteAsync(
            "DELETE FROM replication_field_versions; DELETE FROM replication_ops;");
    }

    private static async Task AssertRecurrenceShadowMatchesAsync(string path, string recurrenceId)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        var expected = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        await using (var row = connection.CreateCommand())
        {
            row.CommandText = """
                SELECT enabled, template, rule, lead_days, next_due, created_at
                FROM recurrences
                WHERE id=$id
                """;
            row.Parameters.AddWithValue("$id", recurrenceId);
            await using var reader = await row.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync(), "recurrence 业务行必须存在。");
            expected["enabled"] = ReplicationSurface.ValueElement("recurrences", "enabled", reader.GetInt32(0));
            expected["template"] = ReplicationSurface.ValueElement("recurrences", "template", reader.GetString(1));
            expected["rule"] = ReplicationSurface.ValueElement("recurrences", "rule", reader.GetString(2));
            expected["lead_days"] = ReplicationSurface.ValueElement("recurrences", "lead_days", reader.GetInt32(3));
            expected["next_due"] = ReplicationSurface.ValueElement("recurrences", "next_due", reader.GetString(4));
            expected["created_at"] = ReplicationSurface.ValueElement("recurrences", "created_at", reader.GetString(5));
        }

        var effective = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        await using (var versions = connection.CreateCommand())
        {
            versions.CommandText = """
                SELECT fv.field, ops.value_json
                FROM replication_field_versions AS fv
                JOIN replication_ops AS ops ON ops.op_id=fv.op_id
                WHERE fv.tbl='recurrences' AND fv.item_id=$id AND fv.field<>'$entity'
                """;
            versions.Parameters.AddWithValue("$id", recurrenceId);
            await using var reader = await versions.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                effective[reader.GetString(0)] = JsonDocument.Parse(reader.GetString(1)).RootElement.Clone();
            }
        }

        CollectionAssert.AreEquivalent(expected.Keys.ToArray(), effective.Keys.ToArray());
        foreach (var (field, expectedValue) in expected)
        {
            Assert.IsTrue(
                JsonElement.DeepEquals(expectedValue, effective[field]),
                $"recurrences.{field} 的有效 shadow 值必须等于业务行。expected={expectedValue.GetRawText()}, actual={effective[field].GetRawText()}");
        }
    }

    private static async Task<SqliteConnection> OpenReadOnlyAsync(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<SqliteConnection> OpenWriteAsync(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadWrite;Pooling=False");
        await connection.OpenAsync();
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL";
        await pragma.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task<long> ScalarLongAsync(string path, string sql)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        return await ScalarLongAsync(connection, sql);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarTextAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task<List<string>> ReadTimelineIdsAsync(string path)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM timeline ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture));
        }

        return ids;
    }

    private static async Task<List<string>> ReadTimelineEventIdsAsync(string path)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT event_id FROM timeline ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static async Task<List<OpRow>> ReadOpsAsync(string path)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT relay_seq, op_id, origin_device_id, origin_seq, batch_id, tbl, item_id,
                   field, kind, value_json, logical_version, base_op_id, created_at
            FROM replication_ops
            ORDER BY relay_seq
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var ops = new List<OpRow>();
        while (await reader.ReadAsync())
        {
            ops.Add(new OpRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetInt64(10),
                reader.GetString(11),
                reader.GetString(12)));
        }

        return ops;
    }

    private static async Task<List<FieldVersionRow>> ReadFieldVersionsAsync(string path)
    {
        await using var connection = await OpenReadOnlyAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT tbl, item_id, field, logical_version, origin_device_id, op_id
            FROM replication_field_versions
            ORDER BY tbl, item_id, field
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<FieldVersionRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new FieldVersionRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return rows;
    }

    private static async Task FlushInOwnTransactionAsync(
        string path,
        Action<ReplicationCollector> add)
    {
        await using var connection = await OpenWriteAsync(path);
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            var collector = new ReplicationCollector();
            add(collector);
            await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, default);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private sealed record OpRow(
        long RelaySeq,
        string OpId,
        string OriginDeviceId,
        long OriginSeq,
        string BatchId,
        string Tbl,
        string ItemId,
        string Field,
        string Kind,
        string ValueJson,
        long LogicalVersion,
        string BaseOpId,
        string CreatedAt);

    private sealed record FieldVersionRow(
        string Tbl,
        string ItemId,
        string Field,
        long LogicalVersion,
        string OriginDeviceId,
        string OpId);
}
