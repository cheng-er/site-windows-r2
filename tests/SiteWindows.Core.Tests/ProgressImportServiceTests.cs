using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressImportServiceTests
{
    [TestMethod]
    public async Task ImportYearlyPlanAsync_ClearsAllAndLoadsIncomingNodesWithOneAudit()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "UPDATE progress_nodes SET locked=1, locked_at='2026-08-08T08:00:00+08:00', locked_by='pc' WHERE id='node-1'");
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "节点一 新计划", status = "进行中", planned_start = "2027-01-01", target_finish = "2027-02-01", is_summary = 0, is_leaf = 1 },
            new { id = "node-3", sequence = "3", title = "节点三 新计划", status = "未开始", planned_start = "2027-03-01", target_finish = "2027-04-01", is_summary = 0, is_leaf = 1 },
        });

        var result = await import.ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(2, result.Cleared);
        Assert.AreEqual(2, result.Loaded);
        var rows = await ReadNodesAsync(database);
        Assert.AreEqual(2, rows.Count);
        CollectionAssert.AreEqual(new[] { "node-1", "node-3" }, rows.Select(row => row.Id).ToArray());
        Assert.AreEqual("节点一 新计划", rows[0].Title, "原锁定节点也必须被新计划替换。");
        Assert.IsTrue(rows.All(row => row.Locked == 0 && row.LockedAt == "" && row.LockedBy == ""));

        var importLogs = (await database.GetEditLogsAsync())
            .Where(row => row.Source == "win-mpp")
            .ToArray();
        Assert.AreEqual(1, importLogs.Length);
        Assert.AreEqual("progress_nodes", importLogs[0].Table);
        Assert.AreEqual("年度导入·清空 2 建 2", importLogs[0].NewValue);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenAnyNodeHasNoId_LeavesExistingNodesUntouched()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[] { new { title = "缺少节点 id" } });

        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => import.ImportYearlyPlanAsync(jsonPath));

        var rows = await ReadNodesAsync(database);
        CollectionAssert.AreEqual(new[] { "node-1", "node-2" }, rows.Select(row => row.Id).ToArray());
        Assert.AreEqual(0, (await database.GetEditLogsAsync()).Count(row => row.Source == "win-mpp"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenInsertFails_RollsBackClearAndAudit()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "duplicate", sequence = "1", title = "首次插入" },
            new { id = "duplicate", sequence = "2", title = "重复主键" },
        });

        await Assert.ThrowsExceptionAsync<SqliteException>(() => import.ImportYearlyPlanAsync(jsonPath));

        var rows = await ReadNodesAsync(database);
        CollectionAssert.AreEqual(new[] { "node-1", "node-2" }, rows.Select(row => row.Id).ToArray());
        Assert.AreEqual(0, (await database.GetEditLogsAsync()).Count(row => row.Source == "win-mpp"));
    }

    private static IProgressImportService OpenImport(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressImportService(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-1', '1', '节点一', '2026-08-08T08:00:00+08:00')");
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-2', '2', '节点二', '2026-08-08T08:00:00+08:00')");
        return database;
    }

    private static async Task<string> WriteJsonAsync(object nodes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"progress-import-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(nodes));
        return path;
    }

    private static async Task<IReadOnlyList<NodeSnapshot>> ReadNodesAsync(TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, title, locked, locked_at, locked_by FROM progress_nodes ORDER BY sequence";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<NodeSnapshot>();
        while (await reader.ReadAsync())
        {
            rows.Add(new NodeSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return rows;
    }

    private sealed record NodeSnapshot(string Id, string Title, int Locked, string LockedAt, string LockedBy);
}
