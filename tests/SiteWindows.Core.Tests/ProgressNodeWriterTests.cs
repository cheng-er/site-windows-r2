using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressNodeWriterTests
{
    private const string GenerationE = "e0000000000000000000000000000005";

    [TestMethod]
    public async Task UpdateNodeAsync_LeavesLegacyLockColumnsUntouchedAndAuditsEachChange()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        await database.ExecuteAsync(
            "UPDATE progress_nodes SET locked=1, locked_at='2026-08-08T08:00:00+08:00', locked_by='legacy' WHERE id='node-1'");
        var writer = OpenWriter(database);

        var node = await writer.UpdateNodeAsync("node-1", new ProgressNodePatch
        {
            LatestProgress = "50%",
            Status = "进行中",
        });

        Assert.AreEqual("进行中", node.Status);
        Assert.AreEqual("50%", node.LatestProgress);
        Assert.AreEqual(1, node.Locked);
        Assert.AreEqual("legacy", node.LockedBy);
        var editLogs = (await database.GetEditLogsAsync())
            .Where(row => row.Table == "progress_nodes" && row.ItemId == "node-1")
            .ToArray();
        CollectionAssert.AreEquivalent(new[] { "latest_progress", "status" }, editLogs.Select(row => row.Field).ToArray());
        Assert.IsTrue(editLogs.All(row => row.Source == "win" && row.Operation == "update"));
        var auditBatch = await ScalarTextAsync(database,
            "SELECT batch_id FROM edit_log WHERE tbl='progress_nodes' AND item_id='node-1' ORDER BY id LIMIT 1");
        var replicationBatch = await ScalarTextAsync(database,
            "SELECT batch_id FROM replication_ops WHERE tbl='progress_nodes' AND item_id='node-1' ORDER BY relay_seq LIMIT 1");
        Assert.IsFalse(string.IsNullOrWhiteSpace(auditBatch));
        Assert.AreEqual(replicationBatch, auditBatch, "ProgressNodeWriter 同事务的审计/复制批必须一致。");
    }

    [TestMethod]
    public async Task AddLocalNodeAsync_UsesDeadColumnDefaultsAndWritesCreateAudit()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var writer = OpenWriter(database);

        var node = await writer.AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "node-local",
            Sequence = "2",
            Title = "本地节点",
        });

        Assert.AreEqual("node-local", node.Id);
        Assert.AreEqual(0, node.Locked);
        Assert.AreEqual("", node.LockedAt);
        Assert.AreEqual("", node.LockedBy);
        var audit = (await database.GetEditLogsAsync()).Single(row => row.ItemId == "node-local");
        Assert.AreEqual("win", audit.Source);
        Assert.AreEqual("create", audit.Operation);
    }

    [TestMethod]
    public async Task DeleteNodeAsync_WritesTombstoneAndDeleteAudit()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        await writer.DeleteNodeAsync("node-1");

        Assert.AreEqual(0L, await database.GetCountAsync("progress_nodes"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        var deviceId = await database.GetMetaAsync("device_id");
        Assert.IsTrue(deviceId.StartsWith("pc-", StringComparison.Ordinal), deviceId);
        Assert.AreEqual(deviceId, await ScalarTextAsync(
            database,
            "SELECT by_device FROM tombstones WHERE id='node-1' AND tbl='progress_nodes'"));
        Assert.AreNotEqual("pc", deviceId);
        var audit = (await database.GetEditLogsAsync()).Single(row => row.ItemId == "node-1");
        Assert.AreEqual("win", audit.Source);
        Assert.AreEqual("delete", audit.Operation);
    }

    [TestMethod]
    public async Task SetLockedAsync_CompatibilityMethodIsDisabledWithoutMutation()
    {
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        var writer = OpenWriter(database);

        await Assert.ThrowsExceptionAsync<NotSupportedException>(() => writer.SetLockedAsync("node-1", true));

        Assert.AreEqual(1L, await database.GetCountAsync("progress_nodes"));
        Assert.AreEqual(0, (await database.GetEditLogsAsync()).Count);
    }

    [TestMethod]
    public async Task AddLocalNodeAsync_WithCurrentGenerationMarker_WritesPhysicalGenerationAndGenerationAnchorInCompleteCreateBatch()
    {
        // CR-034 6.2：current marker 存在时，AddLocalNodeAsync 物理行写当前 ID，
        // 完整 create batch（$entity + 20 字段 + plan_generation_id 锚）同事务落盘。
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        await EstablishCurrentGenerationAsync(database);
        var writer = OpenWriter(database);

        var node = await writer.AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "node-e-gen",
            Sequence = "9",
            Title = "本代新建节点",
            Status = "未开始",
            Gantt = """{"s":"gen"}""",
        });

        Assert.AreEqual(GenerationE, node.PlanGenerationId, "返回模型必须带物理 generation（Core 内部读路径）。");
        Assert.AreEqual(GenerationE, await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='node-e-gen'"), "物理行写当前 generation。");
        var ops = await ReadOpsAsync(database, "node-e-gen");
        var fields = ops.Select(op => op.Field).ToArray();
        Assert.AreEqual(22, ops.Count, "create batch = $entity + 21 字段。");
        CollectionAssert.AreEquivalent(
            new[] { "$entity" }.Concat(ReplicationV2SegmentBuilder.AllNodeFields).Append("plan_generation_id").ToArray(),
            fields,
            "create batch 字段集合。");
        Assert.AreEqual(1, ops.Count(op => op.Field == "plan_generation_id"), "恰一个 generation 锚。");
        var anchor = ops.Single(op => op.Field == "plan_generation_id");
        Assert.AreEqual("set", anchor.Kind);
        Assert.AreEqual($"\"{GenerationE}\"", anchor.ValueJson, "锚值必须是 32 位小写 hex 字符串。");
        Assert.AreEqual(1, ops.Select(op => op.BatchId).Distinct().Count(), "完整 create batch 共用一个 batch_id。");
        Assert.AreEqual(1, ops.Select(op => op.LogicalVersion).Distinct().Count(), "完整 create batch 共用一个 logical_version。");
        Assert.AreEqual(1, ops.Select(op => op.CreatedAt).Distinct().Count(), "完整 create batch 共用一个 created_at。");
        Assert.AreEqual(anchor.OpId, await ScalarTextAsync(
            database,
            "SELECT op_id FROM replication_field_versions WHERE tbl='progress_nodes' AND item_id='node-e-gen' AND field='plan_generation_id'"),
            "generation 锚 FV 指向锚 op。");
        foreach (var op in ops)
        {
            Assert.AreEqual(anchor.BatchId, op.BatchId);
        }

        var editLogs = (await database.GetEditLogsAsync()).Where(row => row.ItemId == "node-e-gen").ToArray();
        Assert.AreEqual(1, editLogs.Length);
        Assert.AreEqual("create", editLogs[0].Operation);
    }

    [TestMethod]
    public async Task AddLocalNodeAsync_WithoutCurrentMarker_PreservesLegacyEmptyGenerationWithoutGenerationOp()
    {
        // CR-034 6.2：无 marker 时保持 legacy 空 generation，绝不发空/非法 generation operation。
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var writer = OpenWriter(database);

        var node = await writer.AddLocalNodeAsync(new ProgressNodeDraft
        {
            Id = "node-e-legacy",
            Sequence = "1",
            Title = "遗留节点",
        });

        Assert.AreEqual("", node.PlanGenerationId, "legacy 物理 generation 为空。");
        Assert.AreEqual("", await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='node-e-legacy'"));
        Assert.AreEqual(0L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE item_id='node-e-legacy' AND field='plan_generation_id'"), "不得发 generation op。");
        var ops = await ReadOpsAsync(database, "node-e-legacy");
        Assert.AreEqual(21, ops.Count, "legacy create batch = $entity + 20 字段，无锚。");
        Assert.IsFalse(ops.Any(op => op.Field == "plan_generation_id"), "legacy 无锚 op。");
    }

    [TestMethod]
    public async Task UpdateNodeAsync_PreservesPhysicalGeneration_DoesNotReemitGenerationAnchor_InheritsViaBaseChain()
    {
        // CR-034 6.2：UpdateNodeAsync 保留物理 generation，不重复发无变化的 plan_generation_id；
        // 普通 update op 通过既有 field base 链继承代际（D-1 resolver 精确归属 current）。
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        await EstablishCurrentGenerationAsync(database);
        var writer = OpenWriter(database);
        await writer.AddLocalNodeAsync(new ProgressNodeDraft { Id = "node-e-upd", Sequence = "1", Title = "更新对象", Status = "未开始" });

        var updated = await writer.UpdateNodeAsync("node-e-upd", new ProgressNodePatch { Status = "进行中" });

        Assert.AreEqual("进行中", updated.Status);
        Assert.AreEqual(GenerationE, updated.PlanGenerationId, "返回模型物理 generation 不变。");
        Assert.AreEqual(GenerationE, await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='node-e-upd'"), "物理 generation 不变。");
        Assert.AreEqual(1L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE item_id='node-e-upd' AND field='plan_generation_id'"), "update 不重发锚（仍是 create 的 1 条）。");
        var updateOp = (await ReadOpsAsync(database, "node-e-upd")).Single(op =>
            op.Field == "status" && op.Kind == "set"
            && JsonDocument.Parse(op.ValueJson).RootElement.GetString() == "进行中");
        Assert.AreEqual(GenerationE, await ResolveGenerationAsync(database, updateOp.OpId), "update op 经 base 链归属当前代。");
    }

    [TestMethod]
    public async Task UpdateNodeAsync_WithoutCurrentMarker_RemainsLegacyAndNeverTouchesGeneration()
    {
        // CR-034 6.2：legacy 下 patch 无法编辑 plan_generation_id（模型无该属性），
        // 更新不产生 generation op、物理 generation 保持 ''。
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-e-legacy2', '1', '旧节点', '2026-08-08T08:00:00+08:00')");
        var writer = OpenWriter(database);

        var updated = await writer.UpdateNodeAsync("node-e-legacy2", new ProgressNodePatch { LatestProgress = "30%" });

        Assert.AreEqual("", updated.PlanGenerationId);
        Assert.AreEqual("", await ScalarTextAsync(database, "SELECT plan_generation_id FROM progress_nodes WHERE id='node-e-legacy2'"));
        Assert.AreEqual(0L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE field='plan_generation_id'"), "全程零 generation op。");
    }

    [TestMethod]
    public async Task DeleteNodeAsync_DoesNotEmitGenerationOp_DeleteInheritsGenerationViaBaseChain()
    {
        // CR-034 6.2：DeleteNodeAsync 不重发 generation；$entity/delete 经 entity base 链归属当前代。
        await using var database = await CreateMigratedDatabaseWithNodeAsync();
        await EstablishCurrentGenerationAsync(database);
        var writer = OpenWriter(database);
        await writer.AddLocalNodeAsync(new ProgressNodeDraft { Id = "node-e-del", Sequence = "1", Title = "待删除", Status = "未开始" });

        await writer.DeleteNodeAsync("node-e-del");

        Assert.AreEqual(0L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM progress_nodes WHERE id='node-e-del'"));
        Assert.AreEqual(1L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM tombstones WHERE id='node-e-del' AND tbl='progress_nodes'"));
        Assert.AreEqual(1L, await ScalarLongAsync(database, "SELECT COUNT(*) FROM replication_ops WHERE item_id='node-e-del' AND field='plan_generation_id'"), "delete 不重发锚（仍是 create 的 1 条）。");
        var deleteOp = (await ReadOpsAsync(database, "node-e-del")).Single(op => op.Field == "$entity" && op.Kind == "delete");
        Assert.AreEqual(GenerationE, await ResolveGenerationAsync(database, deleteOp.OpId), "$entity/delete 经 base 链归属当前代。");
    }

    private static IProgressNodeWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindowsCoreFactory().OpenProgressNodeWriter(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseWithNodeAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-1', '1', '原节点', '2026-08-08T08:00:00+08:00')");
        return database;
    }

    private static async Task<string> ScalarTextAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<long> ScalarLongAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>CR-034 E：用真实 v2 merge 应用一个空 node set 的 marker batch，建立 current generation。</summary>
    private static async Task EstablishCurrentGenerationAsync(TemporaryV11Database database)
    {
        var ops = ReplicationV2SegmentBuilder.ReplacementBatchOps(GenerationE, []);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(ops);
        await new SiteWindowsCoreFactory().OpenReplicationV2MergeService(database.Path)
            .ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment));
    }

    private sealed record OpRow(
        string OpId,
        string BatchId,
        string Table,
        string ItemId,
        string Field,
        string Kind,
        string ValueJson,
        long LogicalVersion,
        string CreatedAt);

    private static async Task<IReadOnlyList<OpRow>> ReadOpsAsync(TemporaryV11Database database, string itemId)
    {
        var rows = new List<OpRow>();
        await using var connection = new SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, batch_id, tbl, item_id, field, kind, value_json, logical_version, created_at
            FROM replication_ops WHERE item_id=$itemId ORDER BY relay_seq
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new OpRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetInt64(7),
                reader.GetString(8)));
        }

        return rows;
    }

    /// <summary>CR-034 E：用产品 D-1 resolver 解析一个已落盘 op 的代际（直接读 op 表构造 ValidatedV2Operation）。</summary>
    private static async Task<string?> ResolveGenerationAsync(TemporaryV11Database database, string opId)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Pooling=False");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind,
                   value_json, logical_version, base_op_id, created_at
            FROM replication_ops WHERE op_id=$opId
            """;
        command.Parameters.AddWithValue("$opId", opId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync(), $"op {opId} 必须存在。");
        var op = new ValidatedV2Operation(
            0,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            System.Text.Json.JsonDocument.Parse(reader.GetString(8)).RootElement.Clone(),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11));
        return await SqliteReplicationV2GenerationResolver.ResolveOperationGenerationAsync(
            connection, transaction, op, CancellationToken.None);
    }
}
