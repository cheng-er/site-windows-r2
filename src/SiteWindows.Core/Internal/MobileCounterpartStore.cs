using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Durable evidence that a Windows item has a mobile-protocol counterpart.  This is deliberately
/// separate from both the volatile sync_outbox retention window and mobile_tombstones: one answers
/// whether a later PC delete must be sent to Android, the other orders an already-issued delete.
/// </summary>
internal sealed record MobileCounterpart(
    string LocalItemId,
    string MobileItemId,
    long ObservedAtMillis,
    string Source);

internal static class MobileCounterpartStore
{
    public static async Task<bool> ExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string localItemId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM mobile_counterparts WHERE local_item_id=$id)";
        command.Parameters.AddWithValue("$id", localItemId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <summary>
    /// A local Windows item has one stable mobile identity.  Re-observations can advance the
    /// evidence timestamp but must never silently remap it to another phone record.
    /// </summary>
    public static async Task UpsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MobileCounterpart candidate,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.LocalItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.MobileItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.Source);
        if (candidate.ObservedAtMillis <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidate), "mobile counterpart 必须带 epoch-ms observation version。");
        }

        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT mobile_item_id, observed_at_ms, source FROM mobile_counterparts WHERE local_item_id=$id";
        select.Parameters.AddWithValue("$id", candidate.LocalItemId);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var existingMobileItemId = reader.GetString(0);
            var observedAtMillis = reader.GetInt64(1);
            if (!string.Equals(existingMobileItemId, candidate.MobileItemId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"事项 {candidate.LocalItemId} 的 mobile counterpart 已映射到 {existingMobileItemId}，拒绝重映射为 {candidate.MobileItemId}。");
            }

            if (candidate.ObservedAtMillis <= observedAtMillis)
            {
                return;
            }

            await reader.DisposeAsync();
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE mobile_counterparts SET observed_at_ms=$at WHERE local_item_id=$id";
            update.Parameters.AddWithValue("$at", candidate.ObservedAtMillis);
            update.Parameters.AddWithValue("$id", candidate.LocalItemId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await reader.DisposeAsync();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO mobile_counterparts(local_item_id, mobile_item_id, observed_at_ms, source)
            VALUES($localItemId, $mobileItemId, $observedAtMillis, $source)
            """;
        insert.Parameters.AddWithValue("$localItemId", candidate.LocalItemId);
        insert.Parameters.AddWithValue("$mobileItemId", candidate.MobileItemId);
        insert.Parameters.AddWithValue("$observedAtMillis", candidate.ObservedAtMillis);
        insert.Parameters.AddWithValue("$source", candidate.Source);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
