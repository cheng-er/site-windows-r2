using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class PeerMergeServiceTests
{
    [TestMethod]
    public async Task MergePeerStateAsync_UsesItemAndFieldClocksWithoutReopeningClosedItem()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, result, closed_at,
              due_at, due_updated_at, remind_at, remind_updated_at, priority, sync_rev)
            VALUES(
              'shared', 'task', '本机旧正文', '2026-08-09T08:00:00+08:00',
              '2026-08-09T10:00:00+08:00', '已闭环', '本机闭环结果',
              '2026-08-09T10:00:00+08:00', '2026-08-20', '2026-08-09T12:00:00+08:00',
              '2026-08-18T09:00:00+08:00', '2026-08-09T09:00:00+08:00', '记录', 3)
            """);

        var peerItem = new SiteItem
        {
            Id = "shared",
            ItemType = "task",
            Text = "对端较新正文",
            CreatedAt = "2026-08-09T08:00:00+08:00",
            UpdatedAt = "2026-08-09T11:00:00+08:00",
            Status = "跟进中",
            DueAt = "2026-08-25",
            DueUpdatedAt = "2026-08-09T11:00:00+08:00",
            RemindAt = "2026-08-19T09:00:00+08:00",
            RemindUpdatedAt = "2026-08-09T13:00:00+08:00",
            Priority = "督办",
            SyncRev = 9,
        };

        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        var result = await merge.MergePeerStateAsync(
            State(9, items: [peerItem]),
            At("2026-08-09T14:00:00+08:00"));

        Assert.IsFalse(result.Skipped);
        Assert.AreEqual(1, result.UpdatedCount);
        Assert.IsTrue(result.ConflictCount >= 3, $"conflicts={result.ConflictCount}");
        Assert.AreEqual("对端较新正文", await ScalarAsync<string>(database, "SELECT text FROM items WHERE id='shared'"));
        Assert.AreEqual("已闭环", await ScalarAsync<string>(database, "SELECT status FROM items WHERE id='shared'"));
        Assert.AreEqual("本机闭环结果", await ScalarAsync<string>(database, "SELECT result FROM items WHERE id='shared'"));
        Assert.AreEqual("2026-08-20", await ScalarAsync<string>(database, "SELECT due_at FROM items WHERE id='shared'"));
        Assert.AreEqual("2026-08-19T09:00:00+08:00", await ScalarAsync<string>(database, "SELECT remind_at FROM items WHERE id='shared'"));
        Assert.AreEqual("9", await database.GetMetaAsync("peer_cursor:pc-peer"));
        Assert.IsTrue((await database.GetEditLogsAsync()).Any(log =>
            log.Source == "win-c2c" && log.ItemId == "shared" && log.Field == "text"));
        var peerAuditBatch = await ScalarAsync<string>(database,
            "SELECT batch_id FROM edit_log WHERE source='win-c2c' AND item_id='shared' AND field='text' ORDER BY id DESC LIMIT 1");
        var peerReplicationBatch = await ScalarAsync<string>(database,
            "SELECT batch_id FROM replication_ops WHERE tbl='items' AND item_id='shared' AND field='text' ORDER BY relay_seq DESC LIMIT 1");
        Assert.IsFalse(string.IsNullOrWhiteSpace(peerAuditBatch));
        Assert.AreEqual(peerReplicationBatch, peerAuditBatch, "PeerMerge 审计与本地 relayed operation 必须共用 batch_id。");

        var logsBefore = await database.GetCountAsync("edit_log");
        var repeated = await merge.MergePeerStateAsync(
            State(9, items: [peerItem]),
            At("2026-08-09T14:01:00+08:00"));
        Assert.IsTrue(repeated.Skipped);
        Assert.AreEqual(logsBefore, await database.GetCountAsync("edit_log"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_AllowsNewerClosedResultWithoutEverReopening()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, status, result, closed_at, sync_rev)
            VALUES('closed', 'task', '本机闭环', '2026-08-09T08:00:00+08:00',
                   '2026-08-09T10:00:00+08:00', '已闭环', '本机结果',
                   '2026-08-09T10:00:00+08:00', 1)
            """);
        var peer = PeerTask("closed", "对端闭环", "2026-08-09T11:00:00+08:00", 2) with
        {
            Status = "已闭环",
            Result = "对端较新结果",
            ClosedAt = "2026-08-09T11:00:00+08:00",
            ClosedBy = "pc-peer",
        };

        await new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path)
            .MergePeerStateAsync(State(2, items: [peer]), At("2026-08-09T12:00:00+08:00"));

        Assert.AreEqual("已闭环", await ScalarAsync<string>(database, "SELECT status FROM items WHERE id='closed'"));
        Assert.AreEqual("对端较新结果", await ScalarAsync<string>(database, "SELECT result FROM items WHERE id='closed'"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_RecordsRejectedOlderPeerValuesAsConflict()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, status, priority, sync_rev)
            VALUES('newer-local', 'task', '本机较新', '2026-08-09T08:00:00+08:00',
                   '2026-08-09T12:00:00+08:00', '未处理', '督办', 5)
            """);
        var olderPeer = PeerTask("newer-local", "对端较旧", "2026-08-09T11:00:00+08:00", 4) with
        {
            Priority = "记录",
        };

        var result = await new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path)
            .MergePeerStateAsync(State(6, items: [olderPeer]), At("2026-08-09T13:00:00+08:00"));

        Assert.AreEqual(0, result.UpdatedCount);
        Assert.IsTrue(result.ConflictCount >= 2, $"conflicts={result.ConflictCount}");
        Assert.AreEqual("本机较新", await ScalarAsync<string>(database, "SELECT text FROM items WHERE id='newer-local'"));
        Assert.IsTrue((await database.GetEditLogsAsync()).Any(log =>
            log.Source == "win-c2c" && log.Operation == "conflict" && log.Field == "text"
            && log.OldValue == "对端较旧" && log.NewValue == "本机较新"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_TombstoneWinsThenNewerLiveStateResurrects()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, status, sync_rev)
            VALUES('victim', 'task', '待删除', '2026-08-09T08:00:00+08:00',
                   '2026-08-09T10:00:00+08:00', '未处理', 1);
            INSERT INTO timeline(item_id, at, by_end, action, content, event_id)
            VALUES('victim', '2026-08-09T08:00:00+08:00', 'pc', 'create', '待删除', 'legacy:pc-fixture:victim');
            """);
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        var deleted = await merge.MergePeerStateAsync(
            State(2, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "victim", Table = "items",
                    DeletedAt = "2026-08-09T11:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T11:30:00+08:00"));

        Assert.AreEqual(1, deleted.DeletedCount);
        Assert.AreEqual(1L, await ScalarAsync<long>(database, "SELECT archived FROM items WHERE id='victim'"));
        Assert.AreEqual(1L, await database.GetCountAsync("timeline"), "归档事项必须保留时间线");

        var olderLive = PeerTask("victim", "旧复活", "2026-08-09T10:30:00+08:00", 3);
        await merge.MergePeerStateAsync(
            State(3, items: [olderLive]),
            At("2026-08-09T11:40:00+08:00"));
        Assert.AreEqual(1L, await ScalarAsync<long>(database, "SELECT archived FROM items WHERE id='victim'"));
        Assert.AreEqual("待删除", await ScalarAsync<string>(database, "SELECT text FROM items WHERE id='victim'"));

        var newerLive = PeerTask("victim", "允许复活", "2026-08-09T12:00:00+08:00", 4);
        var resurrected = await merge.MergePeerStateAsync(
            State(4, items: [newerLive]),
            At("2026-08-09T12:10:00+08:00"));
        Assert.AreEqual(1, resurrected.UpdatedCount);
        Assert.AreEqual(0L, await ScalarAsync<long>(database, "SELECT archived FROM items WHERE id='victim'"));
        Assert.AreEqual("允许复活", await ScalarAsync<string>(database, "SELECT text FROM items WHERE id='victim'"));
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_UnionsTimelineByContentAndRemainsIdempotentAcrossNewCursor()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, status, sync_rev)
            VALUES('shared', 'task', '正文', '2026-08-09T08:00:00+08:00',
                   '2026-08-09T10:00:00+08:00', '未处理', 1);
            INSERT INTO timeline(id, item_id, at, by_end, action, content, event_id)
            VALUES(1, 'shared', '2026-08-09T09:00:00+08:00', 'pc-a', 'note', '已有记录', 'legacy:pc-fixture:1');
            """);
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        var entries = new[]
        {
            new TimelineEntry
            {
                Id = 99, ItemId = "shared", At = "2026-08-09T09:00:00+08:00",
                ByEnd = "pc-a", Action = "note", Content = "已有记录",
            },
            new TimelineEntry
            {
                Id = 1, ItemId = "shared", At = "2026-08-09T10:00:00+08:00",
                ByEnd = "pc-peer", Action = "note", Content = "对端追加",
            },
        };

        await merge.MergePeerStateAsync(State(2, timeline: entries), At("2026-08-09T11:00:00+08:00"));
        Assert.AreEqual(2L, await database.GetCountAsync("timeline"));
        await merge.MergePeerStateAsync(State(3, timeline: entries), At("2026-08-09T11:01:00+08:00"));
        Assert.AreEqual(2L, await database.GetCountAsync("timeline"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_MergesProgressDespiteLocalLockAndCopiesLockState()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, status, updated_at, locked, locked_at, locked_by)
            VALUES('node-1', '1', '本机节点', '本机进度', '2026-08-09T10:00:00+08:00',
                   1, '2026-08-09T10:00:00+08:00', 'pc-local')
            """);
        var peerNode = new ProgressNode
        {
            Id = "node-1", Sequence = "1", Title = "对端节点", Status = "对端进度",
            UpdatedAt = "2026-08-09T11:00:00+08:00", Locked = 0,
        };

        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        await merge.MergePeerStateAsync(
            State(2, progressNodes: [peerNode]),
            At("2026-08-09T12:00:00+08:00"));

        Assert.AreEqual("对端节点", await ScalarAsync<string>(database, "SELECT title FROM progress_nodes WHERE id='node-1'"));
        Assert.AreEqual("对端进度", await ScalarAsync<string>(database, "SELECT status FROM progress_nodes WHERE id='node-1'"));
        Assert.AreEqual(0L, await ScalarAsync<long>(database, "SELECT locked FROM progress_nodes WHERE id='node-1'"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_MergesRecurrenceAndDailyLogByEffectiveUpdateTime()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO recurrences(id, enabled, template, rule, lead_days, next_due, created_at)
            VALUES('r-1', 1, '{"name":"本机"}', 'FREQ=DAILY', 0, '2026-08-10', '2026-08-09T10:00:00+08:00');
            INSERT INTO daily_logs(date, front, sections, src_mtime, imported_at)
            VALUES('2026-08-09', '本机', '{}', 1, '2026-08-09T10:00:00+08:00');
            """);
        var recurrence = new Recurrence
        {
            Id = "r-1", Enabled = 0, Template = "{\"name\":\"对端\"}", Rule = "FREQ=WEEKLY",
            LeadDays = 2, NextDue = "2026-08-16", CreatedAt = "2026-08-09T11:00:00+08:00",
        };
        var daily = new DailyLog
        {
            Date = "2026-08-09", Front = "对端", Sections = "{}", SourceModifiedTime = 2,
            ImportedAt = "2026-08-09T11:00:00+08:00",
        };

        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        await merge.MergePeerStateAsync(
            State(2, recurrences: [recurrence], dailyLogs: [daily]),
            At("2026-08-09T12:00:00+08:00"));

        Assert.AreEqual("FREQ=WEEKLY", await ScalarAsync<string>(database, "SELECT rule FROM recurrences WHERE id='r-1'"));
        Assert.AreEqual("对端", await ScalarAsync<string>(database, "SELECT front FROM daily_logs WHERE date='2026-08-09'"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_PrimaryRelayUsesOnlyExistingPhoneEventsAndHidesEnrichedFields()
    {
        await using var primaryDatabase = await CreateDatabaseAsync();
        await using var secondaryDatabase = await CreateDatabaseAsync();
        var peerItem = new SiteItem
        {
            Id = "secondary-task", ItemType = "task", Text = "从机新建任务",
            CreatedAt = "2026-08-09T10:00:00+08:00", UpdatedAt = "2026-08-09T10:00:00+08:00",
            Status = "未处理", DueAt = "2026-08-20", RemindAt = "2026-08-19T09:00:00+08:00",
            Priority = "督办", SiteArea = "二层", NextAction = "复查", SyncRev = 1,
        };
        var json = State(1, items: [peerItem]);

        var factory = new SiteWindowsCoreFactory();
        await factory.OpenPeerMergeService(primaryDatabase.Path, relayPhoneChanges: true)
            .MergePeerStateAsync(json, At("2026-08-09T11:00:00+08:00"));
        await factory.OpenPeerMergeService(secondaryDatabase.Path, relayPhoneChanges: false)
            .MergePeerStateAsync(json, At("2026-08-09T11:00:00+08:00"));

        var outbox = await primaryDatabase.GetOutboxAsync();
        Assert.AreEqual(1, outbox.Count);
        Assert.AreEqual("create", outbox[0].Event);
        using var payload = JsonDocument.Parse(outbox[0].Payload);
        CollectionAssert.AreEquivalent(
            new[] { "text", "item_type", "due_at", "remind_at" },
            payload.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.IsFalse(payload.RootElement.TryGetProperty("priority", out _));
        Assert.IsFalse(payload.RootElement.TryGetProperty("site_area", out _));
        Assert.AreEqual(0L, await secondaryDatabase.GetCountAsync("sync_outbox"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_FailureRollsBackDataAuditAndCursor()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER reject_peer_progress
            BEFORE INSERT ON progress_nodes WHEN NEW.id='boom'
            BEGIN SELECT RAISE(ABORT, 'boom'); END;
            """);
        var item = PeerTask("will-rollback", "不可残留", "2026-08-09T10:00:00+08:00", 1);
        var node = new ProgressNode
        {
            Id = "boom", Title = "触发回滚", UpdatedAt = "2026-08-09T10:00:00+08:00",
        };
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await Assert.ThrowsExceptionAsync<SqliteException>(() => merge.MergePeerStateAsync(
            State(1, items: [item], progressNodes: [node]),
            At("2026-08-09T11:00:00+08:00")));

        Assert.AreEqual(0L, await database.GetCountAsync("items"));
        Assert.AreEqual(0L, await database.GetCountAsync("edit_log"));
        Assert.AreEqual("", await database.GetMetaAsync("peer_cursor:pc-peer"));
    }

    [TestMethod]
    public async Task RecurrenceDelete_WritesC2CTombstone()
    {
        await using var database = await CreateDatabaseAsync();
        var recurrence = new SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);
        var created = await recurrence.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"删除测试\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-10",
        });

        await recurrence.DeleteAsync(created.Id);

        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual("recurrences", await ScalarAsync<string>(
            database, $"SELECT tbl FROM tombstones WHERE tbl='recurrences' AND id='{created.Id}'"));
    }

    [TestMethod]
    public async Task RecurrenceMutation_RefreshesEndpointLwwClock()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO recurrences(id, enabled, template, rule, lead_days, next_due, created_at)
            VALUES('r-clock', 1,
                   '{"text":"旧任务","biz_type":"计划","priority":"跟进","tags":[]}',
                   'weekly:MON', 0, '2026-08-10T00:00:00+08:00', '2000-01-01T00:00:00+08:00')
            """);
        var recurrence = new SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);

        var updated = await recurrence.UpdateAsync("r-clock", new RecurrenceUpdate
        {
            Template = "{\"text\":\"新任务\",\"biz_type\":\"计划\",\"priority\":\"跟进\",\"tags\":[]}",
            Rule = "weekly:TUE",
            NextDue = "2026-08-11",
        });

        Assert.AreNotEqual("2000-01-01T00:00:00+08:00", updated.CreatedAt);
        Assert.AreEqual(updated.CreatedAt, await ScalarAsync<string>(database, "SELECT created_at FROM recurrences WHERE id='r-clock'"));
    }

    [TestMethod]
    public async Task TombstoneForItemsDoesNotOverwriteProgressNodeTombstoneWithSameId()
    {
        await using var database = await CreateDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO items(id, item_type, text, created_at, updated_at) VALUES('dup-id', 'task', '事项', '2026-08-09T08:00:00+08:00', '2026-08-09T08:00:00+08:00')");
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('dup-id', '1', '节点', '2026-08-09T08:00:00+08:00')");
        var writer = new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path);

        await writer.DeleteNodeAsync("dup-id");
        await new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path).MergePeerStateAsync(
            State(1, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "dup-id", Table = "items",
                    DeletedAt = "2026-08-09T11:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T11:30:00+08:00"));

        Assert.AreEqual(2L, await database.GetCountAsync("tombstones"));
        CollectionAssert.AreEquivalent(
            new[] { "items", "progress_nodes" },
            (await ReadTombstoneTablesAsync(database.Path)).ToArray());
    }

    [TestMethod]
    public async Task MergePeerStateAsync_RejectsDuplicateTombstonePrimaryKey()
    {
        await using var database = await CreateDatabaseAsync();
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => merge.MergePeerStateAsync(
            State(1, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "dup", Table = "items",
                    DeletedAt = "2026-08-09T10:00:00+08:00", ByDevice = "pc-peer",
                },
                new TombstoneEntry
                {
                    Id = "dup", Table = "items",
                    DeletedAt = "2026-08-09T11:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T12:00:00+08:00")));

        StringAssert.Contains(exception.Message, "对端 tombstones 含重复主键");
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_RejectsTombstoneWithIllegalTable()
    {
        await using var database = await CreateDatabaseAsync();
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => merge.MergePeerStateAsync(
            State(1, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "x", Table = "",
                    DeletedAt = "2026-08-09T10:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T12:00:00+08:00")));
        StringAssert.Contains(exception.Message, "不支持的墓碑表");
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => merge.MergePeerStateAsync(
            State(1, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "y", Table = "meta",
                    DeletedAt = "2026-08-09T10:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T12:00:00+08:00")));
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
    }

    [TestMethod]
    public async Task MergePeerStateAsync_AcceptsSameTombstoneIdInDifferentTables()
    {
        await using var database = await CreateDatabaseAsync();
        var merge = new SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);

        await merge.MergePeerStateAsync(
            State(1, tombstones:
            [
                new TombstoneEntry
                {
                    Id = "dup-id", Table = "items",
                    DeletedAt = "2026-08-09T10:00:00+08:00", ByDevice = "pc-peer",
                },
                new TombstoneEntry
                {
                    Id = "dup-id", Table = "progress_nodes",
                    DeletedAt = "2026-08-09T10:00:00+08:00", ByDevice = "pc-peer",
                },
            ]),
            At("2026-08-09T12:00:00+08:00"));

        Assert.AreEqual(2L, await database.GetCountAsync("tombstones"));
        CollectionAssert.AreEquivalent(
            new[] { "items", "progress_nodes" },
            (await ReadTombstoneTablesAsync(database.Path)).ToArray());
    }

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<List<string>> ReadTombstoneTablesAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT tbl FROM tombstones ORDER BY tbl";
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static SiteItem PeerTask(string id, string text, string updatedAt, int syncRev) => new()
    {
        Id = id,
        ItemType = "task",
        Text = text,
        CreatedAt = "2026-08-09T08:00:00+08:00",
        UpdatedAt = updatedAt,
        Status = "未处理",
        Archived = 0,
        SyncRev = syncRev,
    };

    private static string State(
        int watermark,
        IReadOnlyList<SiteItem>? items = null,
        IReadOnlyList<TimelineEntry>? timeline = null,
        IReadOnlyList<Recurrence>? recurrences = null,
        IReadOnlyList<ProgressNode>? progressNodes = null,
        IReadOnlyList<DailyLog>? dailyLogs = null,
        IReadOnlyList<TombstoneEntry>? tombstones = null) =>
        JsonSerializer.Serialize(new PeerEndpointState
        {
            DeviceId = "pc-peer",
            GeneratedAt = "2026-08-09T10:00:00+08:00",
            SyncRevWatermark = watermark,
            Items = items ?? [],
            Timeline = timeline ?? [],
            Recurrences = recurrences ?? [],
            ProgressNodes = progressNodes ?? [],
            DailyLogs = dailyLogs ?? [],
            Tombstones = tombstones ?? [],
        });

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value);

    private static async Task<T> ScalarAsync<T>(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(value!, typeof(T));
    }
}
