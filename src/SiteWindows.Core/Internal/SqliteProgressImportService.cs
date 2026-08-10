using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteProgressImportService(SqliteConnectionFactory connections) : IProgressImportService
{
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
        var incomingNodes = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().ToArray()
            : root.TryGetProperty("progress_nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
                ? nodes.EnumerateArray().ToArray()
                : Array.Empty<JsonElement>();

        return await ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var existingNodes = await ReadAllNodesAsync(connection, transaction, token);
            var existingById = existingNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            var incomingIds = new HashSet<string>(StringComparer.Ordinal);
            var inserted = 0;
            var updated = 0;
            var skippedLocked = 0;
            var missingLocked = 0;
            var at = Now();

            foreach (var element in incomingNodes)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = ReadString(element, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                incomingIds.Add(id);
                if (existingById.TryGetValue(id, out var existing))
                {
                    if (existing.Locked == 1)
                    {
                        skippedLocked++;
                        continue;
                    }

                    if (await UpdateFromJsonAsync(connection, transaction, existing, element, at, token))
                    {
                        updated++;
                    }
                }
                else
                {
                    await InsertFromJsonAsync(connection, transaction, id, element, at, token);
                    inserted++;
                }
            }

            foreach (var (id, existing) in existingById)
            {
                if (incomingIds.Contains(id))
                {
                    continue;
                }

                if (existing.Locked == 1)
                {
                    await MarkMissingAsync(connection, transaction, existing, at, token);
                    missingLocked++;
                }
            }

            return new ProgressImportResult
            {
                Inserted = inserted,
                Updated = updated,
                SkippedLocked = skippedLocked,
                MissingLocked = missingLocked,
                TotalInJson = incomingNodes.Length,
            };
        }, ct);
    }

    private static async Task<IReadOnlyList<ProgressNode>> ReadAllNodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, sequence, title, level1, unit, workface, hierarchy, is_summary,
                   is_leaf, status, planned_start, target_finish, latest_progress,
                   actual_finish_date, updated_at, delay_reason, impact_assessment,
                   recovery_action, delay_note, needs_report, gantt, source,
                   locked, locked_at, locked_by
            FROM progress_nodes
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var nodes = new List<ProgressNode>();
        while (await reader.ReadAsync(ct))
        {
            nodes.Add(ReadNode(reader));
        }

        return nodes;
    }

    private static async Task<bool> UpdateFromJsonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProgressNode existing,
        JsonElement element,
        string at,
        CancellationToken ct)
    {
        var values = ToValues(existing);
        values["sequence"] = ReadString(element, "sequence");
        values["title"] = ReadString(element, "title");
        values["level1"] = ReadString(element, "level1");
        values["unit"] = ReadString(element, "unit");
        values["workface"] = ReadString(element, "workface");
        values["hierarchy"] = ReadString(element, "hierarchy");
        values["is_summary"] = ReadInt(element, "is_summary");
        values["is_leaf"] = ReadInt(element, "is_leaf");
        values["status"] = ReadString(element, "status");
        values["planned_start"] = ReadString(element, "planned_start");
        values["target_finish"] = ReadString(element, "target_finish");
        values["latest_progress"] = ReadString(element, "latest_progress");
        values["actual_finish_date"] = ReadString(element, "actual_finish_date");
        values["updated_at"] = at;
        values["delay_reason"] = ReadString(element, "delay_reason");
        values["impact_assessment"] = ReadString(element, "impact_assessment");
        values["recovery_action"] = ReadString(element, "recovery_action");
        values["delay_note"] = ReadString(element, "delay_note");
        values["needs_report"] = ReadInt(element, "needs_report");
        values["gantt"] = ReadString(element, "gantt", "{}");
        values["source"] = ReadString(element, "source", "{}");
        values["locked"] = 0;
        values["locked_at"] = "";
        values["locked_by"] = "";

        var compareFields = new[]
        {
            "sequence", "title", "level1", "unit", "workface", "hierarchy",
            "is_summary", "is_leaf", "status", "planned_start", "target_finish",
            "latest_progress", "actual_finish_date", "delay_reason", "impact_assessment",
            "recovery_action", "delay_note", "needs_report", "gantt", "source",
        };
        var existingValues = ToValues(existing);
        var unchanged = true;
        foreach (var field in compareFields)
        {
            if (!ValuesEqual(values[field], existingValues[field]))
            {
                unchanged = false;
                break;
            }
        }

        if (unchanged)
        {
            return false;
        }

        await UpdateNodeAsync(connection, transaction, existing.Id, values, ct);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "progress_nodes",
            existing.Id,
            "*",
            "update",
            "",
            "MPP 年度导入覆盖",
            ct);
        return true;
    }

    private static bool ValuesEqual(object a, object b) =>
        string.Equals(
            Convert.ToString(a, CultureInfo.InvariantCulture),
            Convert.ToString(b, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

    private static async Task InsertFromJsonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        JsonElement element,
        string at,
        CancellationToken ct)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = id,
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
            ["locked"] = 0,
            ["locked_at"] = "" ,
            ["locked_by"] = "",
        };

        await InsertNodeAsync(connection, transaction, values, ct);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "progress_nodes",
            id,
            "*",
            "create",
            "",
            "MPP 年度导入新增",
            ct);
    }

    private static async Task MarkMissingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProgressNode existing,
        string at,
        CancellationToken ct)
    {
        var markedSource = MarkMppMissing(existing.Source);
        if (string.Equals(markedSource, existing.Source, StringComparison.Ordinal))
        {
            return;
        }

        var values = ToValues(existing);
        values["updated_at"] = at;
        values["source"] = markedSource;
        await UpdateNodeAsync(connection, transaction, existing.Id, values, ct);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "progress_nodes",
            existing.Id,
            "source",
            "update",
            existing.Source,
            (string)values["source"],
            ct);
    }

    private static string MarkMppMissing(string source)
    {
        try
        {
            using var document = JsonDocument.Parse(source);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return JsonSerializer.Serialize(new { mpp_missing = true });
            }

            var clone = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(source)
                        ?? new Dictionary<string, JsonElement>();
            clone["mpp_missing"] = JsonSerializer.SerializeToElement(true);
            return JsonSerializer.Serialize(clone);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { mpp_missing = true });
        }
    }

    private static async Task UpdateNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        IReadOnlyDictionary<string, object> values,
        CancellationToken ct)
    {
        var columns = new[]
        {
            "sequence", "title", "level1", "unit", "workface", "hierarchy",
            "is_summary", "is_leaf", "status", "planned_start", "target_finish",
            "latest_progress", "actual_finish_date", "updated_at", "delay_reason",
            "impact_assessment", "recovery_action", "delay_note", "needs_report",
            "gantt", "source", "locked", "locked_at", "locked_by",
        };

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE progress_nodes SET {string.Join(", ", columns.Select(c => c + "=$" + c))} WHERE id=$id";
        foreach (var column in columns)
        {
            command.Parameters.AddWithValue("$" + column, values[column]);
        }

        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, object> values,
        CancellationToken ct)
    {
        var columns = new[]
        {
            "id", "sequence", "title", "level1", "unit", "workface", "hierarchy",
            "is_summary", "is_leaf", "status", "planned_start", "target_finish",
            "latest_progress", "actual_finish_date", "updated_at", "delay_reason",
            "impact_assessment", "recovery_action", "delay_note", "needs_report",
            "gantt", "source", "locked", "locked_at", "locked_by",
        };

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO progress_nodes({string.Join(", ", columns)}) " +
                              $"VALUES({string.Join(", ", columns.Select(c => "$" + c))})";
        foreach (var column in columns)
        {
            command.Parameters.AddWithValue("$" + column, values[column]);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertEditLogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string table,
        string itemId,
        string field,
        string operation,
        string oldValue,
        string newValue,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES($at, 'win-mpp', $table, $itemId, $field, $operation, $oldValue, $newValue, 'success')
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Dictionary<string, object> ToValues(ProgressNode node) => new(StringComparer.Ordinal)
    {
        ["id"] = node.Id,
        ["sequence"] = node.Sequence,
        ["title"] = node.Title,
        ["level1"] = node.Level1,
        ["unit"] = node.Unit,
        ["workface"] = node.Workface,
        ["hierarchy"] = node.Hierarchy,
        ["is_summary"] = node.IsSummary,
        ["is_leaf"] = node.IsLeaf,
        ["status"] = node.Status,
        ["planned_start"] = node.PlannedStart,
        ["target_finish"] = node.TargetFinish,
        ["latest_progress"] = node.LatestProgress,
        ["actual_finish_date"] = node.ActualFinishDate,
        ["updated_at"] = node.UpdatedAt,
        ["delay_reason"] = node.DelayReason,
        ["impact_assessment"] = node.ImpactAssessment,
        ["recovery_action"] = node.RecoveryAction,
        ["delay_note"] = node.DelayNote,
        ["needs_report"] = node.NeedsReport,
        ["gantt"] = node.Gantt,
        ["source"] = node.Source,
        ["locked"] = node.Locked,
        ["locked_at"] = node.LockedAt,
        ["locked_by"] = node.LockedBy,
    };

    private static ProgressNode ReadNode(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        Sequence = GetString(reader, 1),
        Title = GetString(reader, 2),
        Level1 = GetString(reader, 3),
        Unit = GetString(reader, 4),
        Workface = GetString(reader, 5),
        Hierarchy = GetString(reader, 6),
        IsSummary = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetInt64(7), CultureInfo.InvariantCulture),
        IsLeaf = reader.IsDBNull(8) ? 0 : Convert.ToInt32(reader.GetInt64(8), CultureInfo.InvariantCulture),
        Status = GetString(reader, 9),
        PlannedStart = GetString(reader, 10),
        TargetFinish = GetString(reader, 11),
        LatestProgress = GetString(reader, 12),
        ActualFinishDate = GetString(reader, 13),
        UpdatedAt = GetString(reader, 14),
        DelayReason = GetString(reader, 15),
        ImpactAssessment = GetString(reader, 16),
        RecoveryAction = GetString(reader, 17),
        DelayNote = GetString(reader, 18),
        NeedsReport = reader.IsDBNull(19) ? 0 : Convert.ToInt32(reader.GetInt64(19), CultureInfo.InvariantCulture),
        Gantt = GetString(reader, 20),
        Source = GetString(reader, 21),
        Locked = reader.IsDBNull(22) ? 0 : Convert.ToInt32(reader.GetInt64(22), CultureInfo.InvariantCulture),
        LockedAt = GetString(reader, 23),
        LockedBy = GetString(reader, 24),
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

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
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var result = await operation(connection, transaction, cancellationToken);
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
}
