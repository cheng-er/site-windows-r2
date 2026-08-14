using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Mobile-protocol tombstones deliberately live outside the C2C <c>tombstones</c> table.
/// The two protocols have different clocks and restore rules: a mobile delete is ordered by
/// epoch milliseconds and is never implicitly restored by a later v1 snapshot.
/// </summary>
internal sealed record MobileTombstone(
    string ItemId,
    string LocalItemId,
    long DeletedAtMillis,
    string Origin,
    string LastKnownType);

internal static class MobileTombstoneStore
{
    public static async Task<MobileTombstone?> ReadAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT item_id, local_item_id, deleted_at_ms, origin, last_known_type
            FROM mobile_tombstones
            WHERE item_id=$itemId
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MobileTombstone(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4))
            : null;
    }

    /// <summary>
    /// Stores the greatest observed delete version. Equal/older repeats are intentionally
    /// idempotent; they may only fill an otherwise unknown local mapping/type and never replace
    /// the winning source or epoch value.
    /// </summary>
    public static async Task<MobileTombstone> UpsertGreatestAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MobileTombstone candidate,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.ItemId);
        if (candidate.DeletedAtMillis <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidate), "mobile tombstone 必须携带正 epoch-ms deleted_at。");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.Origin);
        var existing = await ReadAsync(connection, transaction, candidate.ItemId, cancellationToken);
        if (existing is not null && existing.DeletedAtMillis >= candidate.DeletedAtMillis)
        {
            var mapping = string.IsNullOrWhiteSpace(existing.LocalItemId)
                ? candidate.LocalItemId
                : existing.LocalItemId;
            var type = string.IsNullOrWhiteSpace(existing.LastKnownType)
                ? candidate.LastKnownType
                : existing.LastKnownType;
            if (!string.Equals(mapping, existing.LocalItemId, StringComparison.Ordinal)
                || !string.Equals(type, existing.LastKnownType, StringComparison.Ordinal))
            {
                await using var fill = connection.CreateCommand();
                fill.Transaction = transaction;
                fill.CommandText = """
                    UPDATE mobile_tombstones
                    SET local_item_id=$localItemId, last_known_type=$lastKnownType
                    WHERE item_id=$itemId
                    """;
                fill.Parameters.AddWithValue("$localItemId", mapping);
                fill.Parameters.AddWithValue("$lastKnownType", type);
                fill.Parameters.AddWithValue("$itemId", existing.ItemId);
                await fill.ExecuteNonQueryAsync(cancellationToken);
                return existing with { LocalItemId = mapping, LastKnownType = type };
            }

            return existing;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO mobile_tombstones(item_id, local_item_id, deleted_at_ms, origin, last_known_type)
            VALUES($itemId, $localItemId, $deletedAtMillis, $origin, $lastKnownType)
            ON CONFLICT(item_id) DO UPDATE SET
              local_item_id=excluded.local_item_id,
              deleted_at_ms=excluded.deleted_at_ms,
              origin=excluded.origin,
              last_known_type=excluded.last_known_type
            """;
        command.Parameters.AddWithValue("$itemId", candidate.ItemId);
        command.Parameters.AddWithValue("$localItemId", candidate.LocalItemId);
        command.Parameters.AddWithValue("$deletedAtMillis", candidate.DeletedAtMillis);
        command.Parameters.AddWithValue("$origin", candidate.Origin);
        command.Parameters.AddWithValue("$lastKnownType", candidate.LastKnownType);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return candidate;
    }

    /// <summary>
    /// Materializes the associated C2C item delete marker without ever comparing it to the
    /// mobile epoch-ms clock. The replication operation itself remains the C2C causal source.
    /// </summary>
    public static async Task UpsertC2CItemMarkerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string localItemId,
        string at,
        string byDevice,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device)
            VALUES($id, 'items', $at, $byDevice)
            ON CONFLICT(tbl, id) DO UPDATE SET
              deleted_at=excluded.deleted_at,
              by_device=excluded.by_device
            """;
        command.Parameters.AddWithValue("$id", localItemId);
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$byDevice", byDevice);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
