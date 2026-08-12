using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SqliteAuditLogStoreTests
{
    [TestMethod]
    public void B2_QueryChangeSets_UsesFrozenInterfaceContract()
    {
        Func<IAuditLogStore, AuditLogFilter, CancellationToken, Task<IReadOnlyList<AuditChangeSet>>> query =
            static (store, filter, cancellationToken) => store.QueryChangeSetsAsync(filter, cancellationToken);

        Assert.IsNotNull(query);
    }

    [TestMethod]
    public async Task QueryAsync_NoFilter_ReturnsAllRowsOrderedByIdDescending()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter());

        Assert.AreEqual(5, entries.Count);
        CollectionAssert.AreEqual(new long[] { 5, 4, 3, 2, 1 }, entries.Select(e => e.Id).ToArray());
    }

    [TestMethod]
    public async Task QueryAsync_FilterByItemId_ReturnsMatchingRows()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter { ItemId = "item-a" });

        Assert.AreEqual(3, entries.Count);
        CollectionAssert.AreEqual(new long[] { 3, 2, 1 }, entries.Select(e => e.Id).ToArray());
        Assert.IsTrue(entries.All(e => e.ItemId == "item-a"));
    }

    [TestMethod]
    public async Task QueryAsync_FilterBySource_ReturnsMatchingRows()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter { Source = "mobile" });

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(2, entries[0].Id);
    }

    [TestMethod]
    public async Task QueryAsync_Limit_AppliesCap()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter { Limit = 2 });

        Assert.AreEqual(2, entries.Count);
        CollectionAssert.AreEqual(new long[] { 5, 4 }, entries.Select(e => e.Id).ToArray());
    }

    [TestMethod]
    public async Task QueryAsync_DefaultLimit_Is500()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await SeedManyLogsAsync(database, count: 600);
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter());

        Assert.AreEqual(500, entries.Count);
    }

    [TestMethod]
    public async Task QueryAsync_DateRange_FiltersByAtStringComparison()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter
        {
            FromDate = "2026-08-08T10:00:00+08:00",
            ToDate = "2026-08-08T11:00:00+08:00"
        });

        Assert.AreEqual(2, entries.Count);
        CollectionAssert.AreEqual(new long[] { 5, 4 }, entries.Select(entry => entry.Id).ToArray());
    }

    [TestMethod]
    public async Task QueryAsync_BatchIdFilterAndExportExposePersistedBatchId()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter { BatchId = "batch-a" });

        CollectionAssert.AreEqual(new long[] { 3, 2 }, entries.Select(entry => entry.Id).ToArray());
        Assert.IsTrue(entries.All(entry => entry.BatchId == "batch-a"));

        var jsonl = await store.ExportJsonlAsync(new AuditLogFilter { BatchId = "batch-a" });
        var lines = jsonl.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(2, lines.Length);
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            Assert.AreEqual("batch-a", document.RootElement.GetProperty("batch_id").GetString());
        }
    }

    [TestMethod]
    public async Task QueryChangeSetsAsync_GroupsBatchRowsAndKeepsEachLegacyRowSingleton()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var changeSets = await store.QueryChangeSetsAsync(new AuditLogFilter());

        Assert.AreEqual(4, changeSets.Count);
        AssertChangeSet(changeSets[0], "", "2026-08-08T11:00:00+08:00", "2026-08-08T11:00:00+08:00", 5);
        AssertChangeSet(changeSets[1], "batch-b", "2026-08-08T10:00:00+08:00", "2026-08-08T10:00:00+08:00", 4);
        AssertChangeSet(changeSets[2], "batch-a", "2026-08-08T09:00:00+08:00", "2026-08-08T12:00:00+08:00", 2, 3);
        AssertChangeSet(changeSets[3], "", "2026-08-08T08:00:00+08:00", "2026-08-08T08:00:00+08:00", 1);
    }

    [TestMethod]
    public async Task QueryChangeSetsAsync_ItemTimelineUsesTheSameFilterAsGlobalOverview()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var itemTimeline = await store.QueryChangeSetsAsync(new AuditLogFilter { ItemId = "item-a" });

        Assert.AreEqual(2, itemTimeline.Count);
        AssertChangeSet(itemTimeline[0], "batch-a", "2026-08-08T09:00:00+08:00", "2026-08-08T12:00:00+08:00", 2, 3);
        AssertChangeSet(itemTimeline[1], "", "2026-08-08T08:00:00+08:00", "2026-08-08T08:00:00+08:00", 1);
        Assert.IsTrue(itemTimeline.SelectMany(changeSet => changeSet.Entries).All(entry => entry.ItemId == "item-a"));
    }

    [TestMethod]
    public async Task QueryChangeSetsAsync_DefaultWindowUsesNewestRowsAndCompletesBoundaryBatch()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await SeedManyLogsAsync(database, count: 600);
        await database.ExecuteAsync(
            "UPDATE edit_log SET batch_id='boundary-batch' WHERE id BETWEEN 99 AND 102");
        var store = OpenStore(database);

        var changeSets = await store.QueryChangeSetsAsync(new AuditLogFilter());
        var entries = changeSets.SelectMany(changeSet => changeSet.Entries).ToArray();

        Assert.AreEqual(600L, entries.Max(entry => entry.Id), "审计窗口必须包含最新行，而不是最旧 500 行。");
        Assert.IsFalse(entries.Any(entry => entry.Id == 1), "默认窗口不得永久钉在最早记录。");
        var boundary = changeSets.Single(changeSet => changeSet.BatchId == "boundary-batch");
        CollectionAssert.AreEqual(new long[] { 99, 100, 101, 102 },
            boundary.Entries.Select(entry => entry.Id).ToArray(),
            "跨越窗口边界的 batch 必须完整返回，不得静默显示半批。");
        Assert.AreEqual(502, entries.Length, "500 行窗口应仅为补齐边界批次而扩展。");
    }

    [TestMethod]
    public async Task ExportJsonlAsync_ReturnsValidJsonLines()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var jsonl = await store.ExportJsonlAsync(new AuditLogFilter());
        var lines = jsonl.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        Assert.AreEqual(5, lines.Length);
        foreach (var line in lines)
        {
            var doc = JsonDocument.Parse(line);
            Assert.IsTrue(doc.RootElement.TryGetProperty("id", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("at", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("source", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("tbl", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("item_id", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("field", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("op", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("old_value", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("new_value", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("result", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("batch_id", out _));
        }
    }

    [TestMethod]
    public async Task ExportJsonlAsync_WithFilter_RespectsFilter()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var jsonl = await store.ExportJsonlAsync(new AuditLogFilter { ItemId = "item-b" });
        var lines = jsonl.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        Assert.AreEqual(1, lines.Length);
        Assert.IsTrue(lines[0].Contains("\"item_id\":\"item-b\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExportJsonlAsync_DoesNotContainCredentialKeywords()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var jsonl = await store.ExportJsonlAsync(new AuditLogFilter());

        StringAssert.DoesNotMatch(jsonl, new System.Text.RegularExpressions.Regex("password", RegexOptions.IgnoreCase));
        StringAssert.DoesNotMatch(jsonl, new System.Text.RegularExpressions.Regex("api_key", RegexOptions.IgnoreCase));
        StringAssert.DoesNotMatch(jsonl, new System.Text.RegularExpressions.Regex("username", RegexOptions.IgnoreCase));
    }

    private static IAuditLogStore OpenStore(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenAuditLogStore(database.Path);

    private static async Task<TemporaryV11Database> CreateDatabaseWithLogsAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO edit_log(id, at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES
              (1, '2026-08-08T08:00:00+08:00', 'pc', 'items', 'item-a', 'status', 'update', '未处理', '处理中', 'success'),
              (2, '2026-08-08T09:00:00+08:00', 'mobile', 'items', 'item-b', 'text', 'update', '旧文本', '新文本', 'success'),
              (3, '2026-08-08T10:00:00+08:00', 'pc', 'items', 'item-a', 'due_at', 'update', '', '2026-08-09T09:00:00+08:00', 'success'),
              (4, '2026-08-08T12:00:00+08:00', 'pc', 'items', 'item-c', 'result', 'update', '', '完成', 'success')
            """);
        await database.ExecuteAsync(
            """
            UPDATE edit_log
            SET batch_id = CASE id
                WHEN 2 THEN 'batch-a'
                WHEN 3 THEN 'batch-a'
                WHEN 4 THEN 'batch-b'
                ELSE ''
            END,
            item_id = CASE WHEN id = 2 THEN 'item-a' ELSE item_id END,
            at = CASE id
                WHEN 2 THEN '2026-08-08T12:00:00+08:00'
                WHEN 3 THEN '2026-08-08T09:00:00+08:00'
                WHEN 4 THEN '2026-08-08T10:00:00+08:00'
                ELSE at
            END;

            INSERT INTO edit_log(id, at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES(5, '2026-08-08T11:00:00+08:00', 'pc', 'items', 'item-b', 'owner', 'update', '', 'owner', 'success');
            """);
        return database;
    }

    private static void AssertChangeSet(
        AuditChangeSet changeSet,
        string batchId,
        string firstAt,
        string lastAt,
        params long[] entryIds)
    {
        Assert.AreEqual(batchId, changeSet.BatchId);
        Assert.AreEqual(firstAt, changeSet.FirstAt);
        Assert.AreEqual(lastAt, changeSet.LastAt);
        CollectionAssert.AreEqual(entryIds, changeSet.Entries.Select(entry => entry.Id).ToArray());
    }

    private static async Task SeedManyLogsAsync(TemporaryV11Database database, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await database.ExecuteAsync(
                """
                INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
                VALUES($at, 'pc', 'items', $itemId, 'status', 'update', 'a', 'b', 'success')
                """,
                ("$at", $"2026-08-08T{i:000}:00:00+08:00"),
                ("$itemId", $"item-{i}"));
        }
    }
}
