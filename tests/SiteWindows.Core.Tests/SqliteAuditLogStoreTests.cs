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
    public async Task QueryAsync_NoFilter_ReturnsAllRowsOrderedByIdDescending()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter());

        Assert.AreEqual(4, entries.Count);
        CollectionAssert.AreEqual(new long[] { 4, 3, 2, 1 }, entries.Select(e => e.Id).ToArray());
    }

    [TestMethod]
    public async Task QueryAsync_FilterByItemId_ReturnsMatchingRows()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var entries = await store.QueryAsync(new AuditLogFilter { ItemId = "item-a" });

        Assert.AreEqual(2, entries.Count);
        CollectionAssert.AreEqual(new long[] { 3, 1 }, entries.Select(e => e.Id).ToArray());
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
        CollectionAssert.AreEqual(new long[] { 4, 3 }, entries.Select(e => e.Id).ToArray());
    }

    [TestMethod]
    public async Task QueryAsync_DefaultLimit_Is500()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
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

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(3, entries[0].Id);
    }

    [TestMethod]
    public async Task ExportJsonlAsync_ReturnsValidJsonLines()
    {
        await using var database = await CreateDatabaseWithLogsAsync();
        var store = OpenStore(database);

        var jsonl = await store.ExportJsonlAsync(new AuditLogFilter());
        var lines = jsonl.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        Assert.AreEqual(4, lines.Length);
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
        await database.ExecuteAsync(
            """
            INSERT INTO edit_log(id, at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES
              (1, '2026-08-08T08:00:00+08:00', 'pc', 'items', 'item-a', 'status', 'update', '未处理', '处理中', 'success'),
              (2, '2026-08-08T09:00:00+08:00', 'mobile', 'items', 'item-b', 'text', 'update', '旧文本', '新文本', 'success'),
              (3, '2026-08-08T10:00:00+08:00', 'pc', 'items', 'item-a', 'due_at', 'update', '', '2026-08-09T09:00:00+08:00', 'success'),
              (4, '2026-08-08T12:00:00+08:00', 'pc', 'items', 'item-c', 'result', 'update', '', '完成', 'success')
            """);
        return database;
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
