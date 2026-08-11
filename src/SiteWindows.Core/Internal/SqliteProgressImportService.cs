using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteProgressImportService(SqliteConnectionFactory connections) : IProgressImportService
{
    private static readonly string[] ImportColumns =
    {
        "id", "sequence", "title", "level1", "unit", "workface", "hierarchy",
        "is_summary", "is_leaf", "status", "planned_start", "target_finish",
        "latest_progress", "actual_finish_date", "updated_at", "delay_reason",
        "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source",
    };

    public Task<ProgressImportResult> ImportYearlyPlanAsync(string jsonPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        if (!File.Exists(jsonPath))
        {
            throw new FileNotFoundException("年度计划文件不存在。", jsonPath);
        }

        var json = File.ReadAllText(jsonPath);
        return ImportJsonAsync(json, ct);
    }

    private async Task<ProgressImportResult> ImportJsonAsync(string json, CancellationToken ct)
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

        var incomingNodes = source.ToArray();
        var incomingIds = new string[incomingNodes.Length];
        var firstIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < incomingNodes.Length; index++)
        {
            var id = incomingNodes[index].ValueKind == JsonValueKind.Object
                ? ReadString(incomingNodes[index], "id")
                : "";
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidDataException($"年度计划第 {index + 1} 个节点缺少有效 id，未执行清空。");
            }

            if (firstIndexById.TryGetValue(id, out var firstIndex))
            {
                throw new InvalidDataException(
                    $"年度计划第 {index + 1} 个节点 id 与第 {firstIndex + 1} 个重复，未执行清空。");
            }

            incomingIds[index] = id;
            firstIndexById.Add(id, index);
        }

        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var oldIds = await ReadNodeIdsAsync(connection, transaction, token);
            var newIds = incomingIds.ToHashSet(StringComparer.Ordinal);
            var removedIds = oldIds.Where(id => !newIds.Contains(id)).ToArray();
            var cleared = oldIds.Count;

            // CR-031：先记语义差（移除 → $entity/delete），再执行 SQL 清空重插。
            // SQL 的 clear/reinsert 不是业务 delete/create，不逐条记操作。
            var at = Now();
            foreach (var removedId in removedIds)
            {
                collector.AddRegister(
                    "progress_nodes",
                    removedId,
                    "$entity",
                    "delete",
                    JsonSerializer.SerializeToElement((object?)null),
                    at);
            }

            await ClearNodesAsync(connection, transaction, token);

            for (var index = 0; index < incomingNodes.Length; index++)
            {
                await InsertFromJsonAsync(connection, transaction, incomingNodes[index], at, token);
                RecordNodeFromJson(collector, incomingNodes[index], at);
                await DeleteProgressTombstoneAsync(connection, transaction, incomingIds[index], token);
            }

            if (removedIds.Length > 0)
            {
                var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
                    connection, transaction, token);
                await UpsertRemovedTombstonesAsync(
                    connection, transaction, removedIds, at, deviceId, token);
            }

            var loaded = incomingNodes.Length;
            await InsertImportAuditAsync(
                connection, transaction, at, cleared, loaded, removedIds.Length, token);
            return new ProgressImportResult
            {
                Cleared = cleared,
                Loaded = loaded,
            };
        }, ct);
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

    private static async Task InsertFromJsonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        JsonElement element,
        string at,
        CancellationToken ct)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = ReadString(element, "id"),
            ["sequence"] = ReadString(element, "sequence"),
            ["title"] = ReadString(element, "title"),
            ["level1"] = ReadString(element, "level1"),
            ["unit"] = ReadString(element, "unit"),
            ["workface"] = ReadString(element, "workface"),
            ["hierarchy"] = ReadString(element, "hierarchy"),
            ["is_summary"] = ReadInt(element, "is_summary"),
            ["is_leaf"] = ReadInt(element, "is_leaf"),
            ["status"] = ReadString(element, "status"),
            ["planned_start"] = ReadString(element, "planned_start"),
            ["target_finish"] = ReadString(element, "target_finish"),
            ["latest_progress"] = ReadString(element, "latest_progress"),
            ["actual_finish_date"] = ReadString(element, "actual_finish_date"),
            ["updated_at"] = at,
            ["delay_reason"] = ReadString(element, "delay_reason"),
            ["impact_assessment"] = ReadString(element, "impact_assessment"),
            ["recovery_action"] = ReadString(element, "recovery_action"),
            ["delay_note"] = ReadString(element, "delay_note"),
            ["needs_report"] = ReadInt(element, "needs_report"),
            ["gantt"] = ReadString(element, "gantt", "{}"),
            ["source"] = ReadString(element, "source", "{}"),
        };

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
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES($at, 'win-mpp', 'progress_nodes', 'yearly-plan', '*', 'replace', $oldValue, $newValue, 'success')
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$oldValue", cleared.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(
            "$newValue",
            $"年度导入·清空 {cleared} 建 {loaded}·墓碑 {tombstones}");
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

        return 0;
    }

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private async Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var collector = new ReplicationCollector();
                var result = await operation(connection, transaction, collector, cancellationToken);
                await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, cancellationToken);
                transaction.Commit();
                return result;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    /// <summary>CR-031：年度导入的最终语义——$entity/set + 全部冻结字段（不发 replace_generation）。</summary>
    private static void RecordNodeFromJson(ReplicationCollector collector, JsonElement element, string at)
    {
        var id = ReadString(element, "id");
        collector.AddRegister(
            "progress_nodes",
            id,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);
        foreach (var field in ReplicatedImportFields)
        {
            collector.AddRegister(
                "progress_nodes",
                id,
                field,
                "set",
                ReadNodeValue(element, field),
                at);
        }
    }

    private static JsonElement ReadNodeValue(JsonElement element, string field)
    {
        if (element.TryGetProperty(field, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.Clone();
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return ReplicationSurface.ValueElement("progress_nodes", field, value.GetString() ?? "");
            }
        }

        // 缺省与业务插入路径一致（gantt/source 的默认是 "{}"）。
        var fallback = field is "gantt" or "source" ? "{}" : "";
        return ReplicationSurface.ValueElement("progress_nodes", field, fallback);
    }

    private static readonly string[] ReplicatedImportFields =
    {
        "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
        "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
        "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source",
    };
}
