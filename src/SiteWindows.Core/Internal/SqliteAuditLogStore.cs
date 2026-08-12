using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteAuditLogStore(SqliteConnectionFactory connections) : IAuditLogStore
{
    private const int DefaultLimit = 500;

    public async Task<IReadOnlyList<AuditLogEntry>> QueryAsync(
        AuditLogFilter filter,
        CancellationToken cancellationToken = default)
    {
        return await ReadEntriesAsync(filter, descending: true, cancellationToken);
    }

    public async Task<IReadOnlyList<AuditChangeSet>> QueryChangeSetsAsync(
        AuditLogFilter filter,
        CancellationToken cancellationToken = default)
    {
        var window = await ReadEntriesAsync(filter, descending: true, cancellationToken);
        var entries = window.ToDictionary(entry => entry.Id);
        var boundaryBatchId = window.LastOrDefault()?.BatchId ?? "";
        if (!string.IsNullOrEmpty(boundaryBatchId))
        {
            foreach (var entry in await ReadBatchEntriesAsync(filter, boundaryBatchId, cancellationToken))
            {
                entries.TryAdd(entry.Id, entry);
            }
        }

        var sets = new List<(long LatestId, AuditChangeSet Set)>();
        foreach (var group in entries.Values.GroupBy(
                     entry => string.IsNullOrEmpty(entry.BatchId) ? $"legacy:{entry.Id}" : $"batch:{entry.BatchId}",
                     StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(entry => entry.Id).ToArray();
            var batchId = string.IsNullOrEmpty(ordered[0].BatchId) ? "" : ordered[0].BatchId;
            // L-1：变更集首尾按解析后的时刻（混合偏移下仍正确排序），展示保留原始字符串。
            var byInstant = ordered
                .OrderBy(entry => ParseInstant(entry.At), Comparer<DateTimeOffset?>.Create(
                    (left, right) => (left ?? DateTimeOffset.MaxValue).CompareTo(right ?? DateTimeOffset.MaxValue)))
                .ToArray();
            sets.Add((
                ordered[^1].Id,
                new AuditChangeSet(
                    batchId,
                    byInstant[0].At,
                    byInstant[^1].At,
                    ordered)));
        }

        return sets
            .OrderByDescending(item => item.LatestId)
            .Select(item => item.Set)
            .ToArray();
    }

    private static DateTimeOffset? ParseInstant(string at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private async Task<IReadOnlyList<AuditLogEntry>> ReadBatchEntriesAsync(
        AuditLogFilter filter,
        string batchId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            """
            SELECT id, at, batch_id, source, tbl, item_id, field, op, old_value, new_value, result
            FROM edit_log
            WHERE 1=1
            """);
        ApplyFilters(filter, command, sql);
        sql.Append(" AND batch_id=$boundaryBatchId ORDER BY id DESC");
        command.Parameters.AddWithValue("$boundaryBatchId", batchId);
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<AuditLogEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<string> ExportJsonlAsync(
        AuditLogFilter filter,
        CancellationToken cancellationToken = default)
    {
        var entries = await QueryAsync(filter, cancellationToken);
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            var line = JsonSerializer.Serialize(entry);
            builder.AppendLine(line);
        }

        return builder.ToString();
    }

    private static void ApplyFilters(
        AuditLogFilter filter,
        SqliteCommand command,
        StringBuilder sql)
    {
        if (!string.IsNullOrEmpty(filter.FromDate))
        {
            sql.Append(" AND at>=$fromDate");
            command.Parameters.AddWithValue("$fromDate", filter.FromDate);
        }

        if (!string.IsNullOrEmpty(filter.ToDate))
        {
            sql.Append(" AND at<=$toDate");
            command.Parameters.AddWithValue("$toDate", filter.ToDate);
        }

        if (!string.IsNullOrEmpty(filter.ItemId))
        {
            sql.Append(" AND item_id=$itemId");
            command.Parameters.AddWithValue("$itemId", filter.ItemId);
        }

        if (!string.IsNullOrEmpty(filter.Source))
        {
            sql.Append(" AND source=$source");
            command.Parameters.AddWithValue("$source", filter.Source);
        }

        if (!string.IsNullOrEmpty(filter.BatchId))
        {
            sql.Append(" AND batch_id=$batchId");
            command.Parameters.AddWithValue("$batchId", filter.BatchId);
        }
    }

    private async Task<IReadOnlyList<AuditLogEntry>> ReadEntriesAsync(
        AuditLogFilter filter,
        bool descending,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            """
            SELECT id, at, batch_id, source, tbl, item_id, field, op, old_value, new_value, result
            FROM edit_log
            WHERE 1=1
            """);
        ApplyFilters(filter, command, sql);
        sql.Append(descending ? " ORDER BY id DESC" : " ORDER BY id ASC");
        sql.Append(" LIMIT $limit");
        command.Parameters.AddWithValue("$limit", filter.Limit ?? DefaultLimit);
        command.CommandText = sql.ToString();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<AuditLogEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    private static AuditLogEntry ReadEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        At = reader.IsDBNull(1) ? "" : reader.GetString(1),
        BatchId = reader.IsDBNull(2) ? "" : reader.GetString(2),
        Source = reader.IsDBNull(3) ? "" : reader.GetString(3),
        Table = reader.IsDBNull(4) ? "" : reader.GetString(4),
        ItemId = reader.IsDBNull(5) ? "" : reader.GetString(5),
        Field = reader.IsDBNull(6) ? "" : reader.GetString(6),
        Operation = reader.IsDBNull(7) ? "" : reader.GetString(7),
        OldValue = reader.IsDBNull(8) ? "" : reader.GetString(8),
        NewValue = reader.IsDBNull(9) ? "" : reader.GetString(9),
        Result = reader.IsDBNull(10) ? "" : reader.GetString(10),
    };
}
