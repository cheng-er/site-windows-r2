using System.Globalization;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// B1/R3：设置页诊断四项的 Core 只读服务。只经只读连接（query_only）读数据库自身 meta
/// 与真实结算审计（edit_log 中 recurrences.next_due 的结算写）；最近结算无记录为 null。
/// </summary>
internal sealed class SqliteSettingsDiagnosticsService(
    SqliteConnectionFactory connections) : ISettingsDiagnosticsService
{
    public async Task<SettingsDiagnosticsSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        var schemaVersion = await ReadMetaAsync(connection, "schema_version", cancellationToken) ?? "";
        var lastSettlementAt = await ReadLastSettlementAsync(connection, cancellationToken);
        return new SettingsDiagnosticsSnapshot(schemaVersion, lastSettlementAt);
    }

    private static async Task<string?> ReadMetaAsync(
        SqliteConnection connection,
        string key,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<DateTimeOffset?> ReadLastSettlementAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MAX(at) FROM edit_log
            WHERE tbl='recurrences' AND field='next_due' AND op='update'
            """;
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        if (raw is null || raw == DBNull.Value || string.IsNullOrWhiteSpace(raw.ToString()))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            raw.ToString()!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out var parsed)
            ? parsed
            : null;
    }
}
