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
        Assert.AreEqual("年度导入·清空 2 建 2·墓碑 1", importLogs[0].NewValue);

        var tombstones = await ReadProgressTombstonesAsync(database);
        Assert.AreEqual(1, tombstones.Count);
        Assert.AreEqual("node-2", tombstones[0].Id);
        Assert.IsTrue(tombstones[0].ByDevice.StartsWith("pc-", StringComparison.Ordinal));
        Assert.AreEqual(tombstones[0].ByDevice, await database.GetMetaAsync("device_id"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WritesOnlyRemovedTombstonesAndClearsIncomingHistory()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync("INSERT INTO meta(k, v) VALUES('device_id', 'pc-primary') ON CONFLICT(k) DO UPDATE SET v=excluded.v");
        await database.ExecuteAsync(
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES
              ('node-1', 'progress_nodes', '2026-08-01T08:00:00+08:00', 'pc-old'),
              ('node-2', 'progress_nodes', '2026-08-01T08:00:00+08:00', 'pc-old'),
              ('node-3', 'progress_nodes', '2026-08-01T08:00:00+08:00', 'pc-old')
            """);
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "保留节点" },
            new { id = "node-3", sequence = "3", title = "带回节点" },
        });

        await import.ImportYearlyPlanAsync(jsonPath);

        CollectionAssert.AreEqual(
            new[] { "node-1", "node-3" },
            (await ReadNodesAsync(database)).Select(row => row.Id).ToArray());
        var tombstones = await ReadProgressTombstonesAsync(database);
        Assert.AreEqual(1, tombstones.Count);
        Assert.AreEqual("node-2", tombstones[0].Id);
        Assert.AreEqual("pc-primary", tombstones[0].ByDevice);
        Assert.AreNotEqual("2026-08-01T08:00:00+08:00", tombstones[0].DeletedAt);

        var importLogs = (await database.GetEditLogsAsync())
            .Where(row => row.Source == "win-mpp")
            .ToArray();
        Assert.AreEqual(1, importLogs.Length);
        Assert.AreEqual("年度导入·清空 2 建 2·墓碑 1", importLogs[0].NewValue);
    }

    [TestMethod]
    public async Task ImportAndManualDelete_UseTheSameRealDeviceIdForTombstones()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "保留后手动删除" },
        });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);
        await new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path)
            .DeleteNodeAsync("node-1");

        var deviceId = await database.GetMetaAsync("device_id");
        Assert.IsTrue(deviceId.StartsWith("pc-", StringComparison.Ordinal), deviceId);
        var tombstones = await ReadProgressTombstonesAsync(database);
        Assert.AreEqual(2, tombstones.Count);
        Assert.IsTrue(tombstones.All(row => row.ByDevice == deviceId));
        Assert.IsFalse(tombstones.Any(row => row.ByDevice == "pc"));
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
    public async Task ImportYearlyPlanAsync_WhenIdsRepeat_RejectsBeforeClearing()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "duplicate", sequence = "1", title = "首次插入" },
            new { id = "duplicate", sequence = "2", title = "重复主键" },
        });

        var exception = await Assert.ThrowsExceptionAsync<InvalidDataException>(
            () => import.ImportYearlyPlanAsync(jsonPath));

        StringAssert.Contains(exception.Message, "第 2 个节点 id 与第 1 个重复");
        var rows = await ReadNodesAsync(database);
        CollectionAssert.AreEqual(new[] { "node-1", "node-2" }, rows.Select(row => row.Id).ToArray());
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual(0, (await database.GetEditLogsAsync()).Count(row => row.Source == "win-mpp"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenTombstoneWriteFails_RollsBackEverything()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER fail_progress_import_tombstone
            BEFORE INSERT ON tombstones
            WHEN NEW.tbl='progress_nodes'
            BEGIN
              SELECT RAISE(ABORT, 'injected tombstone failure');
            END
            """);
        var import = OpenImport(database);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "替换后的节点" },
        });

        await Assert.ThrowsExceptionAsync<SqliteException>(() => import.ImportYearlyPlanAsync(jsonPath));

        var rows = await ReadNodesAsync(database);
        CollectionAssert.AreEqual(new[] { "node-1", "node-2" }, rows.Select(row => row.Id).ToArray());
        Assert.AreEqual("节点一", rows[0].Title);
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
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

    private static async Task<IReadOnlyList<TombstoneSnapshot>> ReadProgressTombstonesAsync(
        TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, deleted_at, by_device
            FROM tombstones
            WHERE tbl='progress_nodes'
            ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<TombstoneSnapshot>();
        while (await reader.ReadAsync())
        {
            rows.Add(new TombstoneSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2)));
        }

        return rows;
    }

    private sealed record NodeSnapshot(string Id, string Title, int Locked, string LockedAt, string LockedBy);
    private sealed record TombstoneSnapshot(string Id, string DeletedAt, string ByDevice);
}
