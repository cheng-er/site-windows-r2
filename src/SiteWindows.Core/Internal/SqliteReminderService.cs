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

    public async Task<ReminderScanResult> ScanAsync(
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
        var skipped = new List<ReminderSkipReport>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var itemId = reader.GetString(0);
            var summary = FirstLine(reader.GetString(1));
            var kind = ParseKind(reader.GetString(2));
            var at = reader.GetString(3);
            DateTimeOffset scheduledAt;
            try
            {
                scheduledAt = ParseScheduledAt(itemId, kind, at);
            }
            catch (InvalidOperationException)
            {
                // §8.2：单条坏时间戳只跳过该条并安全上报，绝不中断整轮扫描；
                // 报告只含 ItemId/Kind/Reason，不泄漏原始脏值。
                skipped.Add(new ReminderSkipReport(
                    itemId,
                    kind,
                    "时间戳无法解析为合法时间（已跳过该条提醒）"));
                continue;
            }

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

        return new ReminderScanResult(candidates, skipped);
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
                await ReminderLedger.PreWriteFiredAsync(
                    connection,
                    transaction,
                    itemId,
                    kindText,
                    at,
                    atText,
                    cancellationToken);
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

/// <summary>
/// B1/R3-M6：reminder_fired 台账与 edit_log 审计的共享写入逻辑（单条 SQL，禁止漂移复制）。
/// 供提醒派发（MarkFiredAsync）与周期结算预写（SqliteRecurrenceService）在同一事务内复用。
/// </summary>
internal static class ReminderLedger
{
    /// <summary>同一事务内预写台账；仅新插入时补审计。返回是否实际插入。</summary>
    public static async Task<bool> PreWriteFiredAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        string kind,
        string reminderAt,
        string firedAt,
        CancellationToken cancellationToken)
    {
        var inserted = await InsertFiredAsync(
            connection,
            transaction,
            itemId,
            kind,
            reminderAt,
            firedAt,
            cancellationToken);
        if (inserted)
        {
            await InsertAuditAsync(
                connection,
                transaction,
                firedAt,
                itemId,
                kind,
                reminderAt,
                cancellationToken);
        }

        return inserted;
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
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', 'reminder_fired', $itemId, $kind, 'create', '', $reminderAt, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", auditAt);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$reminderAt", reminderAt);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
