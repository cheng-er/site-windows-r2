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
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder(
            """
            SELECT id, at, source, tbl, item_id, field, op, old_value, new_value, result
            FROM edit_log
            WHERE 1=1
            """);

        ApplyFilters(filter, command, sql);
        sql.Append(" ORDER BY id DESC");

        var limit = filter.Limit ?? DefaultLimit;
        sql.Append(" LIMIT $limit");
        command.Parameters.AddWithValue("$limit", limit);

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
    }

    private static AuditLogEntry ReadEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        At = reader.IsDBNull(1) ? "" : reader.GetString(1),
        Source = reader.IsDBNull(2) ? "" : reader.GetString(2),
        Table = reader.IsDBNull(3) ? "" : reader.GetString(3),
        ItemId = reader.IsDBNull(4) ? "" : reader.GetString(4),
        Field = reader.IsDBNull(5) ? "" : reader.GetString(5),
        Operation = reader.IsDBNull(6) ? "" : reader.GetString(6),
        OldValue = reader.IsDBNull(7) ? "" : reader.GetString(7),
        NewValue = reader.IsDBNull(8) ? "" : reader.GetString(8),
        Result = reader.IsDBNull(9) ? "" : reader.GetString(9),
    };
}
