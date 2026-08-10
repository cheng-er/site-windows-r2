using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressImportServiceTests
{
    [TestMethod]
    public async Task ImportYearlyPlanAsync_InsertsNewAndUpdatesUnlocked()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "节点一 已改", status = "进行中", planned_start = "2026-01-01", target_finish = "2026-02-01", is_summary = 0, is_leaf = 1 },
            new { id = "node-3", sequence = "3", title = "节点三 新增", status = "未开始", planned_start = "2026-03-01", target_finish = "2026-04-01", is_summary = 0, is_leaf = 1 },
        });

        var result = await import.ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(1, result.Inserted);
        Assert.AreEqual(1, result.Updated);
        Assert.AreEqual(0, result.SkippedLocked);
        Assert.AreEqual(0, result.MissingLocked);
        var titles = (await GetTitlesAsync(database)).ToList();
        CollectionAssert.Contains(titles, "节点一 已改");
        CollectionAssert.Contains(titles, "节点三 新增");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_SkipsLockedAndMarksMissing()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            UPDATE progress_nodes SET locked=1, locked_at='2026-08-08T08:00:00+08:00', locked_by='pc'
            WHERE id='node-1'
            """);
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "节点一 试图覆盖", status = "进行中", planned_start = "2026-01-01", target_finish = "2026-02-01", is_summary = 0, is_leaf = 1 },
        });

        var result = await import.ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(0, result.Inserted);
        Assert.AreEqual(0, result.Updated);
        Assert.AreEqual(1, result.SkippedLocked);
        Assert.AreEqual(0, result.MissingLocked);
        var title = await GetTitleAsync(database, "node-1");
        Assert.AreEqual("节点一", title);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_IsIdempotent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-1",
                sequence = "1",
                title = "节点一",
                status = "",
                planned_start = "",
                target_finish = "",
                is_summary = 0,
                is_leaf = 1,
                level1 = "",
                unit = "",
                workface = "",
                hierarchy = "",
            },
        });

        var first = await import.ImportYearlyPlanAsync(jsonPath);
        var second = await import.ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(1, first.Updated);
        Assert.AreEqual(0, second.Inserted);
        Assert.AreEqual(0, second.Updated);
        Assert.AreEqual(2L, await database.GetCountAsync("progress_nodes"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_MissingLockedMarkerIsIdempotent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "UPDATE progress_nodes SET locked=1, locked_at='2026-08-08T08:00:00+08:00', locked_by='pc' WHERE id='node-2'");
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-1",
                sequence = "1",
                title = "节点一",
                status = "",
                planned_start = "",
                target_finish = "",
                is_summary = 0,
                is_leaf = 1,
                level1 = "",
                unit = "",
                workface = "",
                hierarchy = "",
            },
        });

        var first = await import.ImportYearlyPlanAsync(jsonPath);
        var firstSnapshot = await GetNodeImportSnapshotAsync(database, "node-2");
        var editLogCountAfterFirst = (await database.GetEditLogsAsync()).Count;
        var second = await import.ImportYearlyPlanAsync(jsonPath);
        var secondSnapshot = await GetNodeImportSnapshotAsync(database, "node-2");
        var editLogCountAfterSecond = (await database.GetEditLogsAsync()).Count;

        Assert.AreEqual(1, first.MissingLocked);
        Assert.AreEqual(1, second.MissingLocked);
        Assert.AreEqual(firstSnapshot.Source, secondSnapshot.Source);
        Assert.AreEqual(firstSnapshot.UpdatedAt, secondSnapshot.UpdatedAt);
        Assert.AreEqual(editLogCountAfterFirst, editLogCountAfterSecond);
    }

    private static IProgressImportService OpenImport(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressImportService(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('node-1', '1', '节点一', '2026-08-08T08:00:00+08:00')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at)
            VALUES('node-2', '2', '节点二', '2026-08-08T08:00:00+08:00')
            """);
        return database;
    }

    private static async Task<string> WriteJsonAsync(object nodes)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"progress-import-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(nodes));
        return path;
    }

    private static async Task<IReadOnlyList<string>> GetTitlesAsync(TemporaryV11Database database)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT title FROM progress_nodes ORDER BY sequence";
        await using var reader = await command.ExecuteReaderAsync();
        var titles = new List<string>();
        while (await reader.ReadAsync())
        {
            titles.Add(reader.GetString(0));
        }

        return titles;
    }

    private static async Task<string> GetTitleAsync(TemporaryV11Database database, string id)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT title FROM progress_nodes WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return (string)(await command.ExecuteScalarAsync() ?? "");
    }

    private static async Task<(string Source, string UpdatedAt)> GetNodeImportSnapshotAsync(
        TemporaryV11Database database,
        string id)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT source, updated_at FROM progress_nodes WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetString(1));
    }
}
