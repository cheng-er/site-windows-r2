using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteProgressImportService(SqliteConnectionFactory connections) : IProgressImportService
{
    /// <summary>CR-034 C：年度导入显式写 plan_generation_id；绝不显式读写 locked*/sj_last_status。</summary>
    private static readonly string[] ImportColumns =
    {
        "id", "sequence", "title", "level1", "unit", "workface", "hierarchy",
        "is_summary", "is_leaf", "status", "planned_start", "target_finish",
        "latest_progress", "actual_finish_date", "updated_at", "delay_reason",
        "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source", "plan_generation_id",
    };

    public Task<ProgressImportResult> ImportYearlyPlanAsync(string jsonPath, CancellationToken ct = default)
    {
        var json = ReadPlanJson(jsonPath);
        return ImportJsonAsync(json, ct);
    }

    public async Task<ProgressImportResult> ImportYearlyPlanAsync(
        string jsonPath,
        ProgressImportImpact confirmedImpact,
        CancellationToken ct = default)
    {
        // L-2：同一份文件读取只发生一次 —— 重算影响并与用户确认值比对，
        // 不一致即中止。预览与导入之间文件/库被换掉时，用户没确认的破坏量绝不执行。
        var json = ReadPlanJson(jsonPath);
        var currentImpact = await BuildImpactAsync(json, ct);
        if (!Equals(currentImpact, confirmedImpact))
        {
            throw new InvalidOperationException(
                "年度计划文件或事项库状态在预览之后发生了变化，与已确认的影响不一致，导入已中止。请重新预览并确认。");
        }

        return await ImportJsonAsync(json, ct);
    }

    public async Task<ProgressImportImpact> PreviewYearlyPlanImpactAsync(
        string jsonPath,
        CancellationToken cancellationToken = default)
    {
        return await BuildImpactAsync(ReadPlanJson(jsonPath), cancellationToken);
    }

    private async Task<ProgressImportImpact> BuildImpactAsync(
        string json,
        CancellationToken cancellationToken)
    {
        var incomingNodes = ParseIncomingNodes(json);
        var incomingIds = incomingNodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);

        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        var existing = new List<ExistingNode>();
        {
            await using var nodeCommand = connection.CreateCommand();
            nodeCommand.CommandText = "SELECT id, sequence, title FROM progress_nodes ORDER BY id";
            await using var nodeReader = await nodeCommand.ExecuteReaderAsync(cancellationToken);
            while (await nodeReader.ReadAsync(cancellationToken))
            {
                existing.Add(new ExistingNode(
                    nodeReader.GetString(0),
                    nodeReader.IsDBNull(1) ? "" : nodeReader.GetString(1),
                    nodeReader.IsDBNull(2) ? "" : nodeReader.GetString(2)));
            }
        }

        var removed = existing.Where(node => !incomingIds.Contains(node.Id)).ToArray();
        var references = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var node in removed)
        {
            references[node.Id] = [];
        }

        {
            await using var itemCommand = connection.CreateCommand();
            itemCommand.CommandText = "SELECT id, linked_node FROM items WHERE linked_node<>'' ORDER BY id";
            await using var itemReader = await itemCommand.ExecuteReaderAsync(cancellationToken);
            while (await itemReader.ReadAsync(cancellationToken))
            {
                var itemId = itemReader.GetString(0);
                var linkedNode = itemReader.IsDBNull(1) ? "" : itemReader.GetString(1);
                foreach (var node in removed)
                {
                    if (LinkedNodeReferences.ContainsId(linkedNode, node.Id))
                    {
                        references[node.Id].Add(itemId);
                    }
                }
            }
        }

        var impacts = removed
            .Where(node => references[node.Id].Count > 0)
            .Select(node => new ProgressImportLinkImpact(
                node.Id,
                node.Sequence,
                node.Title,
                references[node.Id]))
            .ToArray();
        return new ProgressImportImpact(existing.Count, incomingNodes.Count, impacts);
    }

    private async Task<ProgressImportResult> ImportJsonAsync(string json, CancellationToken ct)
    {
        var incomingNodes = ParseIncomingNodes(json);
        var incomingIds = incomingNodes.Select(node => node.Id).ToArray();

        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var oldIds = await ReadNodeIdsAsync(connection, transaction, token);

            // CR-034 C 验收：历史物理行可能遗留 $ 前缀/超长 ID。若它是 removed，本代代码会发出
            // 接收 helper 必拒的 undeclared $entity/delete，形成不可 relay 的本地完整 batch。
            // 因此在构造 marker/任何 domain write 前对全部旧 ID 做同一 wire key 校验（事务内、clear 前）。
            foreach (var oldId in oldIds)
            {
                ValidateNodeId(oldId, "历史物理节点");
            }

            var newIds = incomingIds.ToHashSet(StringComparer.Ordinal);
            var removedIds = oldIds.Where(id => !newIds.Contains(id)).ToArray();
            var cleared = oldIds.Count;

            // CR-034：年度导入是完整 replace，不是 diff。先对每个节点一次性规范化
            // （一次解析），领域 INSERT 与 journal value 都从同一份 NodeState 取数。
            var states = new NodeState[incomingNodes.Count];
            for (var index = 0; index < incomingNodes.Count; index++)
            {
                states[index] = ReadNodeState(incomingNodes[index].Value);
            }

            // 完整 generation batch 构造（clear 前完成全部输入校验与限制预检）：
            // 1 marker + 每 incoming 节点 ($entity + 20 冻结字段 + plan_generation_id) + 每 removed 节点 $entity/delete。
            // 全部 forcePersist=true：相同内容重复导入仍产生完整 batch；marker 由窄 API 生成。
            var at = Now();
            var generation = Guid.NewGuid().ToString("N");
            collector.AddPlanGenerationReplacement(generation, incomingIds, at);
            for (var index = 0; index < incomingIds.Length; index++)
            {
                var id = incomingIds[index];
                collector.AddRegister(
                    "progress_nodes",
                    id,
                    "$entity",
                    "set",
                    JsonSerializer.SerializeToElement(new { state = "active" }),
                    at,
                    forcePersist: true);
                collector.AddRegister(
                    "progress_nodes",
                    id,
                    "plan_generation_id",
                    "set",
                    JsonSerializer.SerializeToElement(generation),
                    at,
                    forcePersist: true);
                foreach (var field in ReplicatedImportFields)
                {
                    collector.AddRegister(
                        "progress_nodes",
                        id,
                        field,
                        "set",
                        states[index].Values[field],
                        at,
                        forcePersist: true);
                }
            }

            foreach (var removedId in removedIds)
            {
                collector.AddRegister(
                    "progress_nodes",
                    removedId,
                    "$entity",
                    "delete",
                    JsonSerializer.SerializeToElement((object?)null),
                    at,
                    forcePersist: true);
            }

            // CR-034 2.3：限制预检必须在 clear 前；超限整体回滚，不落任何 device/meta/ops/FV/audit/tombstone。
            ReplicationV2Limits.PreflightBatch(collector.Mutations);

            await ClearNodesAsync(connection, transaction, token);

            for (var index = 0; index < incomingIds.Length; index++)
            {
                await InsertFromStateAsync(
                    connection, transaction, incomingIds[index], states[index], at, generation, token);
                await DeleteProgressTombstoneAsync(connection, transaction, incomingIds[index], token);
            }

            if (removedIds.Length > 0)
            {
                var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
                    connection, transaction, token);
                await UpsertRemovedTombstonesAsync(
                    connection, transaction, removedIds, at, deviceId, token);
            }

            var loaded = incomingNodes.Count;
            await InsertImportAuditAsync(
                connection, transaction, at, cleared, loaded, removedIds.Length, token);
            return new ProgressImportResult
            {
                Cleared = cleared,
                Loaded = loaded,
            };
        }, ct);
    }

    /// <summary>CR-034：wire key 校验的唯一入口——incoming 与历史旧 ID 共用（非空、非 $ 前缀、UTF-8 ≤ 128）。</summary>
    private static void ValidateNodeId(string id, string context)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidDataException($"{context} 节点 id 为空，未执行清空。");
        }

        if (id.StartsWith('$'))
        {
            throw new InvalidDataException($"{context} 节点 id 不得以 $ 开头，未执行清空。");
        }

        if (Encoding.UTF8.GetByteCount(id) > 128)
        {
            throw new InvalidDataException($"{context} 节点 id UTF-8 超过 128 字节，未执行清空。");
        }
    }

    private static async Task<IReadOnlyList<string>> ReadNodeIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM progress_nodes ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static string ReadPlanJson(string jsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        if (!File.Exists(jsonPath))
        {
            throw new FileNotFoundException("年度计划文件不存在。", jsonPath);
        }

        return File.ReadAllText(jsonPath);
    }

    /// <summary>导入与预览共用的 JSON 解析、ID 语义与重复校验。</summary>
    private static IReadOnlyList<IncomingNode> ParseIncomingNodes(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        JsonElement.ArrayEnumerator source;
        if (root.ValueKind == JsonValueKind.Array)
        {
            source = root.EnumerateArray();
        }
        else if (root.ValueKind == JsonValueKind.Object
                 && root.TryGetProperty("progress_nodes", out var nodes)
                 && nodes.ValueKind == JsonValueKind.Array)
        {
            source = nodes.EnumerateArray();
        }
        else
        {
            throw new InvalidDataException("年度计划 JSON 必须是节点数组，或包含 progress_nodes 数组。");
        }

        var result = new List<IncomingNode>();
        var firstIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var element in source)
        {
            var index = result.Count;
            var id = element.ValueKind == JsonValueKind.Object ? ReadString(element, "id") : "";
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidDataException($"年度计划第 {index + 1} 个节点缺少有效 id，未执行清空。");
            }

            ValidateNodeId(id, $"年度计划第 {index + 1} 个");
            if (firstIndexById.TryGetValue(id, out var firstIndex))
            {
                throw new InvalidDataException(
                    $"年度计划第 {index + 1} 个节点 id 与第 {firstIndex + 1} 个重复，未执行清空。");
            }

            firstIndexById.Add(id, index);
            result.Add(new IncomingNode(id, element.Clone()));
        }

        return result;
    }

    private static async Task ClearNodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM progress_nodes";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteProgressTombstoneAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM tombstones WHERE id=$id AND tbl='progress_nodes'";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertRemovedTombstonesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> removedIds,
        string at,
        string deviceId,
        CancellationToken ct)
    {
        foreach (var id in removedIds)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO tombstones(id, tbl, deleted_at, by_device)
                VALUES($id, 'progress_nodes', $at, $deviceId)
                  ON CONFLICT(tbl, id) DO UPDATE SET
                    deleted_at=excluded.deleted_at,
                    by_device=excluded.by_device
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$at", at);
            command.Parameters.AddWithValue("$deviceId", deviceId);
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>CR-034 C：领域 INSERT 与 journal value 同源（同一份 NodeState），一次规范化。</summary>
    private static async Task InsertFromStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        NodeState state,
        string at,
        string generation,
        CancellationToken ct)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["updated_at"] = at,
            ["plan_generation_id"] = generation,
        };
        foreach (var field in ReplicatedImportFields)
        {
            values[field] = ToSqlValue(field, state.Values[field]);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO progress_nodes({string.Join(", ", ImportColumns)}) "
                              + $"VALUES({string.Join(", ", ImportColumns.Select(column => "$" + column))})";
        foreach (var column in ImportColumns)
        {
            command.Parameters.AddWithValue("$" + column, values[column]);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>O11：整数导入字段的脏值绝不静默变 0 —— 缺失保持默认 0，存在但格式非法则带字段名大声失败
    /// （该路径会 DELETE 并重建整张 progress_nodes 表，静默 0 会毁掉一行真实数据）。</summary>
    private static object ToSqlValue(string field, JsonElement value)
    {
        if (IntegerImportFields.Contains(field))
        {
            if (value.TryGetInt64(out var n))
            {
                return n;
            }

            throw new ArgumentException($"进度导入字段 '{field}' 的值不是合法整数。", nameof(field));
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? "";
        }

        // gantt/source 等 JSON 文本列：以解析后 JSON 的紧凑文本落库。
        return value.GetRawText();
    }

    private static async Task InsertImportAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        int cleared,
        int loaded,
        int tombstones,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win-mpp', 'progress_nodes', 'yearly-plan', '*', 'replace', $oldValue, $newValue, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$oldValue", cleared.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(
            "$newValue",
            $"年度导入·清空 {cleared} 建 {loaded}·墓碑 {tombstones}");
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string ReadString(JsonElement element, string property, string fallback = "")
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return fallback;
        }

        return value.ValueKind == JsonValueKind.String ? (value.GetString() ?? fallback) : fallback;
    }

    /// <summary>O11：缺失的整数字段保持默认 0；存在但格式非法则带字段名大声失败（清空重建路径上静默 0 即数据破坏）。</summary>
    private static int ReadInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
        {
            return n;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"进度导入字段 '{property}' 的值不是合法整数。", property);
    }

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) =>
        SqliteWriteTransaction.RunWithReplicationAsync(connections, operation, cancellationToken);

    /// <summary>CR-034 C：完整 generation batch 的节点规范化。一次解析出冻结 20 字段；
    /// plan_generation_id 绝不从输入 JSON 接受或比较，始终由本次新 generation 注入。</summary>
    private static NodeState ReadNodeState(JsonElement element)
    {
        var values = ReplicatedImportFields.ToDictionary(
            field => field,
            field => ReadNodeValue(element, field),
            StringComparer.Ordinal);
        return new NodeState(values);
    }

    private static JsonElement ReadNodeValue(JsonElement element, string field)
    {
        if (IntegerImportFields.Contains(field))
        {
            return ReplicationSurface.ValueElement("progress_nodes", field, ReadInt(element, field));
        }

        // 缺省与业务插入路径一致（gantt/source 的默认是 "{}"）。
        var fallback = field is "gantt" or "source" ? "{}" : "";
        return ReplicationSurface.ValueElement(
            "progress_nodes",
            field,
            ReadString(element, field, fallback));
    }

    private static readonly string[] ReplicatedImportFields = ReplicationSurface.ProgressNodeFields
        .Where(field => !string.Equals(field, "plan_generation_id", StringComparison.Ordinal))
        .ToArray();

    private static readonly HashSet<string> IntegerImportFields = new(StringComparer.Ordinal)
    {
        "is_summary", "is_leaf", "needs_report",
    };

    private sealed record NodeState(IReadOnlyDictionary<string, JsonElement> Values);

    private sealed record IncomingNode(string Id, JsonElement Value);

    private sealed record ExistingNode(string Id, string Sequence, string Title);
}
