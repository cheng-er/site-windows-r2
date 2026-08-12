using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ProgressImportServiceTests
{
    [TestMethod]
    public async Task PreviewYearlyPlanImpactAsync_ReportsOnlyRemovedIdsStillReferencedAndDoesNotWrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, linked_node) VALUES
              ('item-a', 'task', 'exact-first', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', 'node-1'),
              ('item-z', 'task', 'exact-second', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', 'node-1'),
              ('item-sequence', 'task', 'same-sequence', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', '1'),
              ('item-title', 'task', 'same-title', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', 'node one');
            """);
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-2", sequence = "2", title = "node two" },
            new { id = "node-3", sequence = "1", title = "node one" },
        });

        var impact = await OpenImport(database).PreviewYearlyPlanImpactAsync(jsonPath);

        Assert.AreEqual(2, impact.ExistingNodeCount);
        Assert.AreEqual(2, impact.IncomingNodeCount);
        Assert.AreEqual(1, impact.RemovedReferencedNodes.Count);
        var removed = impact.RemovedReferencedNodes.Single();
        Assert.AreEqual("node-1", removed.NodeId);
        Assert.AreEqual("1", removed.Sequence);
        Assert.AreEqual("节点一", removed.Title);
        CollectionAssert.AreEqual(new[] { "item-a", "item-z" }, removed.ReferencingItemIds.ToArray());
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path));
    }

    [TestMethod]
    public async Task PreviewYearlyPlanImpactAsync_RejectsInvalidPlanTheSameWayAsImportWithoutWrites()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[] { new { title = "missing-id" } });
        var before = await SnapshotAsync(database.Path);
        var import = OpenImport(database);

        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => import.PreviewYearlyPlanImpactAsync(jsonPath));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => import.ImportYearlyPlanAsync(jsonPath));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_PreservesHistoricalLinkedNodeTextAndNeverRebindsBySequenceOrTitle()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at, linked_node)
            VALUES('historical-link', 'task', 'preserve link', '2026-08-08T08:00:00+08:00', '2026-08-08T08:00:00+08:00', 'node-1');
            """);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-2", sequence = "2", title = "node two" },
            new { id = "node-3", sequence = "1", title = "节点一" },
        });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(
            "node-1",
            await ScalarTextAsync(database.Path, "SELECT linked_node FROM items WHERE id='historical-link'"));
        Assert.AreEqual(0L, Convert.ToInt64(
            await ScalarTextAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='node-1'"),
            CultureInfo.InvariantCulture));
        Assert.AreEqual(1L, Convert.ToInt64(
            await ScalarTextAsync(database.Path, "SELECT COUNT(*) FROM progress_nodes WHERE id='node-3'"),
            CultureInfo.InvariantCulture));
    }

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
        var auditBatch = await ScalarTextAsync(database.Path,
            "SELECT batch_id FROM edit_log WHERE source='win-mpp' ORDER BY id DESC LIMIT 1");
        var replicationBatch = await ScalarTextAsync(database.Path,
            "SELECT batch_id FROM replication_ops ORDER BY relay_seq DESC LIMIT 1");
        Assert.IsFalse(string.IsNullOrWhiteSpace(auditBatch));
        Assert.AreEqual(replicationBatch, auditBatch, "ProgressImport 审计必须与 replacement collector 批次一致。");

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

    // ─────────────────────── CR-034 阶段 C 红灯：年度导入完整 generation replacement batch ───────────────────────

    [TestMethod]
    public async Task ImportYearlyPlanAsync_FirstImport_WritesCompleteGenerationBatchWithExactCount()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "节点一 新计划" },
            new { id = "node-3", sequence = "3", title = "节点三 新计划" },
        });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        var ops = await ReadOpsAsync(database);
        Assert.AreEqual(1 + 2 * 22 + 1, ops.Count, "首代 batch 必须为 1 + N*22 + removedDeletes。");
        var marker = ops.Single(op => op.Kind == "replace_generation");
        Assert.AreEqual("progress_nodes", marker.Tbl);
        Assert.AreEqual("$plan", marker.ItemId);
        Assert.AreEqual("$generation", marker.Field);
        Assert.AreEqual("", marker.BaseOpId, "首代 marker base_op_id 必须为空。");

        string generation;
        using (var markerDoc = JsonDocument.Parse(marker.ValueJson))
        {
            generation = markerDoc.RootElement.GetProperty("plan_generation_id").GetString()!;
            Assert.IsTrue(Regex.IsMatch(generation, @"\A[0-9a-f]{32}\z"), generation);
            CollectionAssert.AreEqual(
                new[] { "node-1", "node-3" },
                markerDoc.RootElement.GetProperty("node_ids").EnumerateArray().Select(id => id.GetString()!).ToArray(),
                "node_ids 必须 ordinal 排序。");
        }

        await using (var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM progress_nodes WHERE plan_generation_id=$generation";
            command.Parameters.AddWithValue("$generation", generation);
            Assert.AreEqual(2L, Convert.ToInt64(await command.ExecuteScalarAsync()), "业务行物理 plan_generation_id 必须等于本次 generation。");
        }

        var validated = await ReadValidatedOpsAsync(database);
        var result = ReplicationV2GenerationBatch.Validate(validated);
        Assert.AreEqual(2, result.NodeIds.Count);
        CollectionAssert.AreEqual(new[] { "node-1", "node-3" }, result.NodeIds.ToArray());
        Assert.AreEqual(1, validated.Select(op => op.BatchId).Distinct().Count(), "全批共享一个 batch_id。");
        Assert.AreEqual(1, validated.Select(op => op.LogicalVersion).Distinct().Count(), "全批共享一个 logical_version。");
        Assert.AreEqual(1, validated.Select(op => op.CreatedAt).Distinct().Count(), "全批共享一个 created_at。");
        CollectionAssert.AreEqual(
            Enumerable.Range(1, validated.Count).Select(value => (long)value).ToList(),
            validated.Select(op => op.OriginSeq).ToList(),
            "origin_seq 必须按 ordinal 连续。");
        Assert.AreEqual("$plan", validated[0].ItemId, "marker 在 ordinal 排序下必须最先。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_NodeOpValuesMatchBusinessRowsAndFieldVersionsPointAtOps()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-1",
                sequence = "1",
                title = "节点一 新计划",
                status = "进行中",
                planned_start = "2027-01-01",
                is_summary = 0,
                is_leaf = 1,
                needs_report = 1,
                gantt = """{"milestone":"2027-03-01"}""",
            },
        });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        var ops = await ReadOpsAsync(database);
        var fvs = await ReadFieldVersionsAsync(database);
        var marker = ops.Single(op => op.Kind == "replace_generation");
        var markerFv = fvs.Single(f => f.Tbl == "progress_nodes" && f.ItemId == "$plan" && f.Field == "$generation");
        Assert.AreEqual(marker.OpId, markerFv.OpId, "marker FV 必须指向 marker op。");

        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sequence, title, level1, unit, workface, hierarchy, is_summary, is_leaf, status,
                   planned_start, target_finish, latest_progress, actual_finish_date, delay_reason,
                   impact_assessment, recovery_action, delay_note, needs_report, gantt, source,
                   plan_generation_id
            FROM progress_nodes WHERE id='node-1'
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        var businessValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var fields = ReplicationV2SegmentBuilder.AllNodeFieldsWithGeneration;
        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index];
            businessValues[field] = field switch
            {
                "is_summary" or "is_leaf" or "needs_report" => JsonSerializer.SerializeToElement(reader.GetInt32(index)),
                "gantt" or "source" => JsonDocument.Parse(reader.GetString(index)).RootElement.Clone(),
                _ => JsonSerializer.SerializeToElement(reader.GetString(index)),
            };
        }

        foreach (var field in fields)
        {
            var op = ops.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == "node-1" && candidate.Field == field);
            using var opDoc = JsonDocument.Parse(op.ValueJson);
            Assert.IsTrue(
                JsonElement.DeepEquals(opDoc.RootElement, businessValues[field]),
                $"op value_json({field}) 必须与业务行一致。");
            var fv = fvs.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == "node-1" && candidate.Field == field);
            Assert.AreEqual(op.OpId, fv.OpId, $"FV({field}) 必须指向本批对应 op。");
        }

        var entityOp = ops.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == "node-1" && candidate.Field == "$entity");
        using var entityDoc = JsonDocument.Parse(entityOp.ValueJson);
        Assert.AreEqual("active", entityDoc.RootElement.GetProperty("state").GetString());
        var entityFv = fvs.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == "node-1" && candidate.Field == "$entity");
        Assert.AreEqual(entityOp.OpId, entityFv.OpId);
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_SecondIdenticalImport_NewGenerationFullBatchNotFiltered()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "节点一" },
            new { id = "node-2", sequence = "2", title = "节点二" },
        });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);
        var first = await ReadOpsAsync(database);
        var firstMarker = first.Single(op => op.Kind == "replace_generation");
        var firstGeneration = GetGeneration(firstMarker.ValueJson);

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);
        var second = await ReadOpsAsync(database);
        Assert.AreEqual(first.Count * 2, second.Count, "完全相同内容再次导入仍是完整 batch，不得被 no-op 过滤。");
        var secondBatch = second.Skip(first.Count).ToArray();
        Assert.AreEqual(1 + 2 * 22, secondBatch.Length, "第二次无 removed，仍为 1 + N*22。");
        var secondMarker = secondBatch.Single(op => op.Kind == "replace_generation");
        var secondGeneration = GetGeneration(secondMarker.ValueJson);
        Assert.AreNotEqual(firstGeneration, secondGeneration, "每次导入必须新建 generation，严禁回用旧 ID。");
        Assert.AreEqual(firstMarker.OpId, secondMarker.BaseOpId, "第二代 marker base 必须指向第一代 marker。");

        var fvs = await ReadFieldVersionsAsync(database);
        foreach (var nodeId in new[] { "node-1", "node-2" })
        {
            foreach (var field in ReplicationV2SegmentBuilder.AllNodeFieldsWithGeneration.Append("$entity"))
            {
                var fv = fvs.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == nodeId && candidate.Field == field);
                Assert.IsTrue(
                    secondBatch.Any(op => op.OpId == fv.OpId),
                    $"{nodeId}/{field} 的 FV 必须指向第二批 op，不得残留第一代。");
            }
        }

        var markerFv = fvs.Single(candidate => candidate.Field == "$generation");
        Assert.AreEqual(secondMarker.OpId, markerFv.OpId, "marker FV 必须指向第二批 marker。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_ReplacementRemovesNodes_WritesDeleteTombstoneAndClearsIncomingHistory()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO tombstones(id, tbl, deleted_at, by_device) VALUES ('node-1', 'progress_nodes', '2026-08-01T08:00:00+08:00', 'pc-old')");
        var jsonPath = await WriteJsonAsync(new[] { new { id = "node-1", sequence = "1", title = "保留节点" } });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        CollectionAssert.AreEqual(
            new[] { "node-1" },
            (await ReadNodesAsync(database)).Select(row => row.Id).ToArray(),
            "物理 node set 必须精确收敛。");
        var ops = await ReadOpsAsync(database);
        Assert.AreEqual(1 + 1 * 22 + 1, ops.Count);
        var deleteOp = ops.Single(op => op.Kind == "delete");
        Assert.AreEqual("node-2", deleteOp.ItemId);
        using (var deleteDoc = JsonDocument.Parse(deleteOp.ValueJson))
        {
            Assert.AreEqual(JsonValueKind.Null, deleteDoc.RootElement.ValueKind, "removed $entity/delete 值必须为 null。");
        }

        var tombstones = await ReadProgressTombstonesAsync(database);
        Assert.AreEqual(1, tombstones.Count, "incoming 历史 tombstone 必须清除，removed 必须 upsert。");
        Assert.AreEqual("node-2", tombstones[0].Id);

        var fvs = await ReadFieldVersionsAsync(database);
        var deleteFv = fvs.Single(candidate => candidate.Tbl == "progress_nodes" && candidate.ItemId == "node-2" && candidate.Field == "$entity");
        Assert.AreEqual(deleteOp.OpId, deleteFv.OpId, "removed 节点 $entity FV 必须指向本批 delete。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_EmptyPlan_NewMarkerWithEmptyNodeIdsClearsAllNodes()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(Array.Empty<object>());

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual(0, (await ReadNodesAsync(database)).Count, "空计划必须清除全部旧节点。");
        var ops = await ReadOpsAsync(database);
        Assert.AreEqual(1 + 2, ops.Count, "空计划 = marker + 每个旧节点一个 $entity/delete。");
        var marker = ops.Single(op => op.Kind == "replace_generation");
        using (var doc = JsonDocument.Parse(marker.ValueJson))
        {
            Assert.AreEqual(0, doc.RootElement.GetProperty("node_ids").GetArrayLength(), "空计划 marker 必须 node_ids=[]。");
            Assert.IsTrue(Regex.IsMatch(doc.RootElement.GetProperty("plan_generation_id").GetString()!, @"\A[0-9a-f]{32}\z"));
        }

        CollectionAssert.AreEqual(
            new[] { "node-1", "node-2" },
            (await ReadProgressTombstonesAsync(database)).Select(row => row.Id).ToArray(),
            "每个旧节点必须有本批 tombstone。");
        var validated = await ReadValidatedOpsAsync(database);
        Assert.IsNotNull(ReplicationV2GenerationBatch.Validate(validated), "空计划 batch 必须通过 helper 结构验证。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_DollarPrefixOrOversizeId_RejectedBeforeAnyWrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = await SnapshotAsync(database.Path);

        var dollarPath = await WriteJsonAsync(new[] { new { id = "$node", sequence = "1", title = "非法" } });
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => OpenImport(database).ImportYearlyPlanAsync(dollarPath));
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "$ 前缀 id 必须零写入。");

        var oversizePath = await WriteJsonAsync(new[] { new { id = new string('n', 129), sequence = "1", title = "非法" } });
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => OpenImport(database).ImportYearlyPlanAsync(oversizePath));
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "UTF-8 超 128 字节 id 必须零写入。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_OperationCountOverTenThousand_RejectedBeforeClear()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var nodes = Enumerable.Range(1, 455)
            .Select(i => new { id = $"n{i:D3}", sequence = i.ToString(CultureInfo.InvariantCulture), title = $"节点 {i}" })
            .ToArray();
        var jsonPath = await WriteJsonAsync(nodes);

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "超上限", "op 数超 10,000 必须 clear 前拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "op 数超限必须零写入。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_SingleValueOverOneMiB_RejectedBeforeClear()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = new string('a', 1_100_000) },
        });

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "MiB", "单 value 超 1 MiB 必须 clear 前拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "单 value 超限必须零写入。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_EstimatedSegmentOver16MiB_RejectedBeforeClear()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = await SnapshotAsync(database.Path);
        var bigJson = $$"""{"data":"{{new string('x', 40_000)}}"}""";
        var nodes = Enumerable.Range(1, 300)
            .Select(i => new { id = $"n{i:D3}", sequence = i.ToString(CultureInfo.InvariantCulture), title = "t", gantt = bigJson, source = bigJson })
            .ToArray();
        var jsonPath = await WriteJsonAsync(nodes);

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "MiB", "保守 wire-size 超 16 MiB 必须 clear 前拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "wire-size 超限必须零写入。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_RemovedLegacyDollarId_RejectedWithZeroWrites()
    {
        // 历史物理行可能遗留 $ 前缀/超长 ID；若它是 removed，必须 clear 前拒绝，
        // 否则会发出接收 helper 必拒的 undeclared $entity/delete，形成不可 relay 的本地 batch。
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('$legacy', '9', '旧幽灵', '2026-08-01T08:00:00+08:00')");
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[] { new { id = "node-1", sequence = "1", title = "合法计划" } });

        var exception = await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "以 $ 开头", "历史 $ 前缀 ID 必须明确拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "历史 $ 前缀 ID 必须 clear 前拒绝且全库零写入。");
        Assert.AreEqual(0, (await ReadOpsAsync(database)).Count, "不得产生任何 marker/ops。");
        Assert.AreEqual(0, (await ReadFieldVersionsAsync(database)).Count, "不得产生 FV。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_RemovedOversizeLegacyId_RejectedWithZeroWrites()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES($id, '9', '旧超长', '2026-08-01T08:00:00+08:00')",
            ("$id", new string('n', 129)));
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[] { new { id = "node-1", sequence = "1", title = "合法计划" } });

        var exception = await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "128 字节", "历史超长 ID 必须明确拒绝。");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "历史超长 ID 必须 clear 前拒绝且全库零写入。");
        Assert.AreEqual(0, (await ReadOpsAsync(database)).Count, "不得产生任何 marker/ops。");
        Assert.AreEqual(0, (await ReadFieldVersionsAsync(database)).Count, "不得产生 FV。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenDomainInsertFails_RollsBackWholeDatabase()
    {
        // clear 允许、INSERT 失败：新故障点覆盖。
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_insert BEFORE INSERT ON progress_nodes WHEN NEW.id='node-3' BEGIN SELECT RAISE(ABORT, 'insert'); END");
    }

    private static async Task AssertImportRollsBackEverythingAsync(
        TemporaryV11Database database,
        string triggerSql)
    {
        await database.ExecuteAsync(triggerSql);
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "替换后的节点一" },
            new { id = "node-3", sequence = "3", title = "新增节点三" },
        });

        await Assert.ThrowsExceptionAsync<SqliteException>(() => OpenImport(database).ImportYearlyPlanAsync(jsonPath));

        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "故障注入必须全库逐行快照完全一致。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenDomainClearFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_clear BEFORE DELETE ON progress_nodes BEGIN SELECT RAISE(ABORT, 'clear'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenRemovedTombstoneFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_tombstone BEFORE INSERT ON tombstones WHEN NEW.tbl='progress_nodes' BEGIN SELECT RAISE(ABORT, 'tombstone'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenImportAuditFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_audit BEFORE INSERT ON edit_log WHEN NEW.source='win-mpp' BEGIN SELECT RAISE(ABORT, 'audit'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenMarkerOpFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_marker BEFORE INSERT ON replication_ops WHEN NEW.kind='replace_generation' BEGIN SELECT RAISE(ABORT, 'marker'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenNodeOpFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_node_op BEFORE INSERT ON replication_ops WHEN NEW.tbl='progress_nodes' AND NEW.kind='set' BEGIN SELECT RAISE(ABORT, 'node op'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenFieldVersionFails_RollsBackWholeDatabase()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await AssertImportRollsBackEverythingAsync(
            database,
            "CREATE TRIGGER fail_import_fv BEFORE INSERT ON replication_field_versions BEGIN SELECT RAISE(ABORT, 'fv'); END");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WhenGenerationFieldVersionLastWriteFails_RollsBackThenRetrySucceeds()
    {
        // F 独立故障环：只拦截冻结 marker tuple 的 field-version 写，不能用“任意 FV 失败”代替。
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            CREATE TRIGGER fail_import_generation_fv
            BEFORE INSERT ON replication_field_versions
            WHEN NEW.tbl='progress_nodes' AND NEW.item_id='$plan' AND NEW.field='$generation'
            BEGIN
              SELECT RAISE(ABORT, 'generation field-version last-write');
            END
            """);
        var before = await SnapshotAsync(database.Path);
        var jsonPath = await WriteJsonAsync(new[]
        {
            new { id = "node-1", sequence = "1", title = "替换后的节点一" },
            new { id = "node-3", sequence = "3", title = "新增节点三" },
        });

        var failure = await Assert.ThrowsExceptionAsync<SqliteException>(() =>
            OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(failure.Message, "generation field-version last-write");
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path),
            "generation FV 写失败后，domain/audit/ops/FV/tombstone/meta 必须逐行完全回滚。");
        Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));

        await database.ExecuteAsync("DROP TRIGGER fail_import_generation_fv");
        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        var operations = await ReadOpsAsync(database);
        var marker = operations.Single(op =>
            op.Tbl == "progress_nodes"
            && op.ItemId == "$plan"
            && op.Field == "$generation"
            && op.Kind == "replace_generation");
        var markerFieldVersion = (await ReadFieldVersionsAsync(database)).Single(candidate =>
            candidate.Tbl == "progress_nodes"
            && candidate.ItemId == "$plan"
            && candidate.Field == "$generation");
        Assert.AreEqual(marker.OpId, markerFieldVersion.OpId, "重试成功后 marker FV 必须精确指向本批 marker op。");
        var generation = GetGeneration(marker.ValueJson);
        Assert.IsTrue((await ReadNodesAsync(database)).All(node => node.PlanGenerationId == generation),
            "重试成功后所有物理节点必须属于 marker generation。");
        Assert.AreEqual("ok", await ScalarTextAsync(database.Path, "PRAGMA integrity_check"));
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_KeepsShadowModeAndNoEndpointBaselineAuthorityMeta()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[] { new { id = "node-1", sequence = "1", title = "保留节点" } });

        await OpenImport(database).ImportYearlyPlanAsync(jsonPath);

        Assert.AreEqual("1.9", await database.GetMetaAsync("schema_version"));
        Assert.AreEqual("shadow", await database.GetMetaAsync("replication_v2_mode"));
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM meta WHERE k IN ('replication_endpoint_generation','replication_baseline_id','replication_authority_device_id')";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "不得新增 endpoint/baseline/authority meta。");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM replication_peer_cursors";
            Assert.AreEqual(0L, Convert.ToInt64(await command.ExecuteScalarAsync()), "年度导入不得新增/推进 peer cursor。");
        }
    }

    private static async Task<IReadOnlyList<OpRow>> ReadOpsAsync(TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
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

    private static async Task<IReadOnlyList<ValidatedV2Operation>> ReadValidatedOpsAsync(TemporaryV11Database database) =>
        (await ReadOpsAsync(database))
        .Select(op => new ValidatedV2Operation(
            op.RelaySeq,
            op.OpId,
            op.OriginDeviceId,
            op.OriginSeq,
            op.BatchId,
            op.Tbl,
            op.ItemId,
            op.Field,
            op.Kind,
            JsonDocument.Parse(op.ValueJson).RootElement.Clone(),
            op.LogicalVersion,
            op.BaseOpId,
            op.CreatedAt))
        .ToArray();

    private static async Task<IReadOnlyList<FieldVersionRow>> ReadFieldVersionsAsync(TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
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

    private static string GetGeneration(string markerValueJson)
    {
        using var doc = JsonDocument.Parse(markerValueJson);
        return doc.RootElement.GetProperty("plan_generation_id").GetString()!;
    }

    private static async Task<List<string>> SnapshotAsync(string path)
    {
        var rows = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        foreach (var table in new[]
        {
            "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log",
            "replication_ops", "replication_field_versions", "replication_peer_cursors",
            "tombstones", "sync_conflicts", "meta",
        })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY 1";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = new string[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    values[index] = reader.IsDBNull(index)
                        ? "<null>"
                        : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
                }

                rows.Add(table + ":" + string.Join("|", values));
            }
        }

        return rows;
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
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
        command.CommandText = "SELECT id, title, locked, locked_at, locked_by, plan_generation_id FROM progress_nodes ORDER BY sequence";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<NodeSnapshot>();
        while (await reader.ReadAsync())
        {
            rows.Add(new NodeSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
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

    private sealed record NodeSnapshot(
        string Id,
        string Title,
        int Locked,
        string LockedAt,
        string LockedBy,
        string PlanGenerationId);
    private sealed record TombstoneSnapshot(string Id, string DeletedAt, string ByDevice);

    [TestMethod]
    public async Task ImportYearlyPlanAsync_MalformedInteger_FailsLoudlyWithFieldName()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-3",
                sequence = "3",
                title = "坏整数",
                is_summary = "不是数字",
                is_leaf = 1,
                needs_report = 0,
            },
        });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(
            () => OpenImport(database).ImportYearlyPlanAsync(jsonPath));
        StringAssert.Contains(exception.Message, "is_summary", "脏整数必须点名违规字段。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WithConfirmedImpact_AbortsWhenStateDiverged()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-3",
                sequence = "3",
                title = "新节点",
                status = "未开始",
                is_summary = 0,
                is_leaf = 1,
                needs_report = 0,
            },
        });
        var importer = OpenImport(database);
        var impact = await importer.PreviewYearlyPlanImpactAsync(jsonPath);

        await database.ExecuteAsync(
            "INSERT INTO progress_nodes(id, sequence, title, updated_at) VALUES('node-4', '4', '预览后新增', '2026-08-08T08:00:00+08:00')");

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => importer.ImportYearlyPlanAsync(jsonPath, impact),
            "库状态与已确认影响不一致时必须中止导入。");
        var nodes = await ReadNodesAsync(database);
        Assert.IsTrue(nodes.Any(node => node.Id == "node-4"), "中止后库保持预览后的原状（node-4 仍在）。");
        Assert.IsFalse(nodes.Any(node => node.Id == "node-3"), "中止后不得写入未确认的新节点。");
    }

    [TestMethod]
    public async Task ImportYearlyPlanAsync_WithConfirmedImpact_SucceedsWhenUnchanged()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var jsonPath = await WriteJsonAsync(new[]
        {
            new
            {
                id = "node-3",
                sequence = "3",
                title = "新节点",
                status = "未开始",
                is_summary = 0,
                is_leaf = 1,
                needs_report = 0,
            },
        });
        var importer = OpenImport(database);
        var impact = await importer.PreviewYearlyPlanImpactAsync(jsonPath);

        var result = await importer.ImportYearlyPlanAsync(jsonPath, impact);

        Assert.AreEqual(2, result.Cleared);
        Assert.AreEqual(1, result.Loaded);
        var nodes = await ReadNodesAsync(database);
        Assert.IsTrue(nodes.Any(node => node.Id == "node-3"), "状态未变时导入正常完成。");
    }
}
