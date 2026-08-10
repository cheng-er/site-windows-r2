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
        for (var index = 0; index < incomingNodes.Length; index++)
        {
            if (incomingNodes[index].ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(ReadString(incomingNodes[index], "id")))
            {
                throw new InvalidDataException($"年度计划第 {index + 1} 个节点缺少有效 id，未执行清空。");
            }
        }

        return await ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            var cleared = await CountNodesAsync(connection, transaction, token);
            await ClearNodesAsync(connection, transaction, token);

            var at = Now();
            foreach (var element in incomingNodes)
            {
                await InsertFromJsonAsync(connection, transaction, element, at, token);
            }

            var loaded = incomingNodes.Length;
            await InsertImportAuditAsync(connection, transaction, at, cleared, loaded, token);
            return new ProgressImportResult
            {
                Cleared = cleared,
                Loaded = loaded,
            };
        }, ct);
    }

    private static async Task<int> CountNodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM progress_nodes";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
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
        command.Parameters.AddWithValue("$newValue", $"年度导入·清空 {cleared} 建 {loaded}");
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
