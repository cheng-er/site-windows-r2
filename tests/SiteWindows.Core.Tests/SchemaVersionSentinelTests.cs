using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SchemaVersionSentinelTests
{
    [TestMethod]
    public void DictionaryHeader_MatchesMigratorTargetSchemaVersion()
    {
        var path = DictionaryPath();
        Assert.IsTrue(File.Exists(path), $"missing current data dictionary: {path}");
        using var reader = new StreamReader(path);
        var firstLine = (reader.ReadLine() ?? string.Empty).Trim();
        Assert.AreEqual(
            $"schema_version: \"{SqliteSchemaMigrator.TargetSchemaVersion}\"",
            firstLine,
            "dictionary header schema_version must match SqliteSchemaMigrator.TargetSchemaVersion");
    }

    [TestMethod]
    public async Task MigratedTempDatabase_ItemsColumnsMatchDictionaryAndSurface()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        var pragmaColumns = await database.GetColumnsAsync("items");
        var expectedItems = ItemSurface.AllColumns.Append("sj_last_status").ToArray();
        CollectionAssert.AreEquivalent(
            expectedItems,
            pragmaColumns.ToArray(),
            "migrated items columns = ItemSurface.AllColumns union sj_last_status");

        var markdown = await File.ReadAllTextAsync(DictionaryPath());
        foreach (var column in expectedItems)
        {
            Assert.IsTrue(
                markdown.Contains($"`{column}`", StringComparison.Ordinal),
                $"dictionary must document column `{column}`");
        }

        string[] tables =
        [
            "items", "meta", "timeline", "edit_log", "sync_outbox", "daily_logs",
            "progress_nodes", "recurrences", "reminder_fired", "tombstones",
            "mobile_tombstones", "mobile_counterparts", "replication_ops",
            "replication_field_versions", "replication_peer_cursors", "sync_conflicts",
        ];

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n";
            command.Parameters.AddWithValue("$n", table);
            var count = Convert.ToInt64(await command.ExecuteScalarAsync());
            Assert.AreEqual(1L, count, $"migrated database must contain table {table}");
            Assert.IsTrue(
                markdown.Contains($"`{table}`", StringComparison.Ordinal),
                $"dictionary must document table `{table}`");
        }
    }

    private static string DictionaryPath() =>
        Path.Combine(ContractCatalog.DirectoryPath, "02-数据字典（现行）.md");
}
