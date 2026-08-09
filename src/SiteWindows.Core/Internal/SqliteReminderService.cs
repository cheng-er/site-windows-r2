using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Reads due/preparation reminders from the local pool and records only this computer's fired
/// notifications. The ledger key contains the original timestamp, so changing that timestamp
/// naturally makes the reminder eligible again.
/// </summary>
internal sealed class SqliteReminderService(SqliteConnectionFactory connections) : IReminderService
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private static readonly Regex ExplicitOffset = new(
        @"(?:Z|[+-]\d{2}:\d{2})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<IReadOnlyList<ReminderCandidate>> ScanAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, text, 'due' AS kind, due_at AS reminder_at
            FROM items
            WHERE item_type IN ('issue', 'task')
              AND status <> '已闭环'
              AND due_at <> ''
              AND NOT EXISTS (
                SELECT 1
                FROM reminder_fired
                WHERE reminder_fired.item_id=items.id
                  AND reminder_fired.kind='due'
                  AND reminder_fired.at=items.due_at
              )
            UNION ALL
            SELECT id, text, 'remind' AS kind, remind_at AS reminder_at
            FROM items
            WHERE item_type IN ('issue', 'task')
              AND status <> '已闭环'
              AND remind_at <> ''
              AND NOT EXISTS (
                SELECT 1
                FROM reminder_fired
                WHERE reminder_fired.item_id=items.id
                  AND reminder_fired.kind='remind'
                  AND reminder_fired.at=items.remind_at
              )
            ORDER BY reminder_at ASC, id ASC, kind ASC
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<ReminderCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var itemId = reader.GetString(0);
            var summary = FirstLine(reader.GetString(1));
            var kind = ParseKind(reader.GetString(2));
            var at = reader.GetString(3);
            var scheduledAt = ParseScheduledAt(itemId, kind, at);
            if (scheduledAt > now)
            {
                continue;
            }

            candidates.Add(new ReminderCandidate(
                itemId,
                kind,
                at,
                kind == ReminderKind.Remind ? "该开始准备" : "今天到期",
                summary));
        }

        return candidates;
    }

    public async Task MarkFiredAsync(
        string itemId,
        ReminderKind kind,
        string at,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(at);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var atText = FormatTimestamp(DateTimeOffset.UtcNow.ToOffset(ChinaOffset));
                var kindText = ToStorageKind(kind);
                var inserted = await InsertFiredAsync(
                    connection,
                    transaction,
                    itemId,
                    kindText,
                    at,
                    atText,
                    cancellationToken);
                if (inserted)
                {
                    await InsertAuditAsync(
                        connection,
                        transaction,
                        atText,
                        itemId,
                        kindText,
                        at,
                        cancellationToken);
                }

                transaction.Commit();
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

    private static async Task<bool> InsertFiredAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        string kind,
        string reminderAt,
        string firedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO reminder_fired(item_id, kind, at, fired_at)
            VALUES($itemId, $kind, $reminderAt, $firedAt)
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$reminderAt", reminderAt);
        command.Parameters.AddWithValue("$firedAt", firedAt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task InsertAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string auditAt,
        string itemId,
        string kind,
        string reminderAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES($at, 'win', 'reminder_fired', $itemId, $kind, 'create', '', $reminderAt, 'success')
            """;
        command.Parameters.AddWithValue("$at", auditAt);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$reminderAt", reminderAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ReminderKind ParseKind(string value) => value switch
    {
        "due" => ReminderKind.Due,
        "remind" => ReminderKind.Remind,
        _ => throw new InvalidOperationException($"Unsupported reminder kind '{value}'."),
    };

    private static string ToStorageKind(ReminderKind kind) => kind switch
    {
        ReminderKind.Due => "due",
        ReminderKind.Remind => "remind",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static DateTimeOffset ParseScheduledAt(string itemId, ReminderKind kind, string value)
    {
        if (ExplicitOffset.IsMatch(value))
        {
            if (DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces,
                    out var withOffset))
            {
                return withOffset;
            }

            throw InvalidTimestamp(itemId, kind);
        }

        if (DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var localTime))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified), ChinaOffset);
        }

        throw InvalidTimestamp(itemId, kind);
    }

    private static InvalidOperationException InvalidTimestamp(string itemId, ReminderKind kind) =>
        new($"Reminder time for item '{itemId}' ({ToStorageKind(kind)}) is not a valid timestamp.");

    private static string FirstLine(string text)
    {
        var lineBreak = text.IndexOfAny(['\r', '\n']);
        return lineBreak < 0 ? text : text[..lineBreak];
    }

    private static string FormatTimestamp(DateTimeOffset value) => value.ToString(
        "yyyy-MM-ddTHH:mm:ss.fffzzz",
        CultureInfo.InvariantCulture);
}
