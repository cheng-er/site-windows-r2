using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteRecurrenceService(
    SqliteConnectionFactory connections,
    SqliteItemWriter itemWriter) : IRecurrenceService
{
    private static readonly SemaphoreSlim SettlementGate = new(1, 1);
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private static readonly Regex ExplicitOffset = new(
        @"(?:Z|[+-]\d{2}:\d{2})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<IReadOnlyList<Recurrence>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, enabled, template, rule, lead_days, next_due, created_at
            FROM recurrences
            ORDER BY created_at DESC, id DESC
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Recurrence>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRecurrence(reader));
        }

        return rows;
    }

    public async Task<Recurrence?> GetByIdAsync(
        string recurrenceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurrenceId);
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, enabled, template, rule, lead_days, next_due, created_at
            FROM recurrences
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", recurrenceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecurrence(reader) : null;
    }

    public Task<Recurrence> CreateAsync(
        RecurrenceDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var definition = ValidatedDefinition.Create(
            draft.Template,
            draft.Rule,
            draft.LeadDays,
            draft.NextDue);
        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var recurrence = new Recurrence
            {
                Id = NewRecurrenceId(),
                Enabled = draft.Enabled ? 1 : 0,
                Template = definition.TemplateJson,
                Rule = definition.Rule.Text,
                LeadDays = definition.LeadDays,
                NextDue = FormatTimestamp(definition.NextDue),
                CreatedAt = Now(),
            };
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO recurrences(id, enabled, template, rule, lead_days, next_due, created_at)
                VALUES($id, $enabled, $template, $rule, $leadDays, $nextDue, $createdAt)
                """;
            AddRecurrenceParameters(command, recurrence);
            await command.ExecuteNonQueryAsync(token);
            RecordRecurrenceCreate(collector, recurrence);
            await InsertAuditAsync(
                connection,
                transaction,
                recurrence.CreatedAt,
                recurrence.Id,
                "",
                "create",
                "",
                JsonSerializer.Serialize(recurrence),
                token);
            return recurrence;
        }, cancellationToken);
    }

    public Task<Recurrence> UpdateAsync(
        string recurrenceId,
        RecurrenceUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurrenceId);
        ArgumentNullException.ThrowIfNull(update);
        var definition = ValidatedDefinition.Create(
            update.Template,
            update.Rule,
            update.LeadDays,
            update.NextDue);
        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadRequiredAsync(connection, transaction, recurrenceId, token);
            var at = Now();
            var updated = existing with
            {
                Template = definition.TemplateJson,
                Rule = definition.Rule.Text,
                LeadDays = definition.LeadDays,
                NextDue = FormatTimestamp(definition.NextDue),
                // Endpoint v1.0 has no separate recurrence.updated_at; created_at is the
                // frozen-format effective LWW clock and therefore advances on mutations.
                CreatedAt = at,
            };
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE recurrences
                SET template=$template, rule=$rule, lead_days=$leadDays, next_due=$nextDue,
                    created_at=$createdAt
                WHERE id=$id
                """;
            AddRecurrenceParameters(command, updated);
            await command.ExecuteNonQueryAsync(token);
            RecordRecurrenceChanges(collector, existing, updated, at);
            await InsertAuditAsync(
                connection,
                transaction,
                at,
                recurrenceId,
                "",
                "update",
                JsonSerializer.Serialize(existing),
                JsonSerializer.Serialize(updated),
                token);
            return updated;
        }, cancellationToken);
    }

    public Task<Recurrence> SetEnabledAsync(
        string recurrenceId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurrenceId);
        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadRequiredAsync(connection, transaction, recurrenceId, token);
            var newValue = enabled ? 1 : 0;
            if (existing.Enabled == newValue)
            {
                return existing;
            }

            var at = Now();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE recurrences SET enabled=$enabled, created_at=$at WHERE id=$id";
            command.Parameters.AddWithValue("$enabled", newValue);
            command.Parameters.AddWithValue("$at", at);
            command.Parameters.AddWithValue("$id", recurrenceId);
            await command.ExecuteNonQueryAsync(token);
            var updated = existing with { Enabled = newValue, CreatedAt = at };
            RecordRecurrenceChanges(collector, existing, updated, at);
            await InsertAuditAsync(
                connection,
                transaction,
                at,
                recurrenceId,
                "enabled",
                "update",
                existing.Enabled.ToString(CultureInfo.InvariantCulture),
                newValue.ToString(CultureInfo.InvariantCulture),
                token);
            return updated;
        }, cancellationToken);
    }

    public Task DeleteAsync(
        string recurrenceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurrenceId);
        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadRequiredAsync(connection, transaction, recurrenceId, token);
            var at = Now();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM recurrences WHERE id=$id";
            command.Parameters.AddWithValue("$id", recurrenceId);
            await command.ExecuteNonQueryAsync(token);
            collector.AddRegister(
                "recurrences",
                recurrenceId,
                "$entity",
                "delete",
                JsonSerializer.SerializeToElement((object?)null),
                at);
            await using var tombstone = connection.CreateCommand();
            tombstone.Transaction = transaction;
            tombstone.CommandText = """
                INSERT INTO tombstones(id, tbl, deleted_at, by_device)
                VALUES($id, 'recurrences', $at, COALESCE((SELECT v FROM meta WHERE k='device_id'), ''))
                ON CONFLICT(tbl, id) DO UPDATE SET
                  deleted_at=excluded.deleted_at, by_device=excluded.by_device
                """;
            tombstone.Parameters.AddWithValue("$id", recurrenceId);
            tombstone.Parameters.AddWithValue("$at", at);
            await tombstone.ExecuteNonQueryAsync(token);
            await InsertAuditAsync(
                connection,
                transaction,
                at,
                recurrenceId,
                "",
                "delete",
                JsonSerializer.Serialize(existing),
                "",
                token);
            return true;
        }, cancellationToken);
    }

    public async Task<RecurrenceSettlementResult> SettleAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await SettlementGate.WaitAsync(cancellationToken);
        try
        {
            var generated = new List<SiteItem>();
            var skippedTotal = 0;
            var suppressedTotal = 0;
            foreach (var recurrence in await GetAllAsync(cancellationToken))
            {
                var outcome = await ExecuteWriteAsync<SettledOccurrence?>(async (connection, transaction, collector, token) =>
                {
                    var current = await ReadOptionalAsync(
                        connection,
                        transaction,
                        recurrence.Id,
                        token);
                    if (current is null || current.Enabled == 0)
                    {
                        return null;
                    }

                    var definition = ValidatedDefinition.Create(
                        current.Template,
                        current.Rule,
                        current.LeadDays,
                        current.NextDue);
                    if (definition.NextDue > now)
                    {
                        return null;
                    }

                    var settlement = CalculateSettlement(definition.Rule, definition.NextDue, now);
                    var nextDue = FormatTimestamp(settlement.NextDue);
                    var remindAt = definition.LeadDays > 0
                        ? FormatTimestamp(settlement.DueAt.AddDays(-definition.LeadDays))
                        : "";
                    var changedAt = Now();
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        UPDATE recurrences
                        SET next_due=$newNextDue, created_at=$changedAt
                        WHERE id=$id AND enabled=1 AND next_due=$expectedNextDue
                        """;
                    command.Parameters.AddWithValue("$newNextDue", nextDue);
                    command.Parameters.AddWithValue("$changedAt", changedAt);
                    command.Parameters.AddWithValue("$id", current.Id);
                    command.Parameters.AddWithValue("$expectedNextDue", current.NextDue);
                    if (await command.ExecuteNonQueryAsync(token) != 1)
                    {
                        return null;
                    }

                    // CR-031：next_due 与 created_at（v1 有效时钟）同批落 shadow。
                    collector.AddRegister(
                        "recurrences",
                        current.Id,
                        "next_due",
                        "set",
                        ReplicationSurface.ValueElement("recurrences", "next_due", nextDue),
                        changedAt);
                    collector.AddRegister(
                        "recurrences",
                        current.Id,
                        "created_at",
                        "set",
                        ReplicationSurface.ValueElement("recurrences", "created_at", changedAt),
                        changedAt);

                    await InsertAuditAsync(
                        connection,
                        transaction,
                        changedAt,
                        current.Id,
                        "next_due",
                        "update",
                        current.NextDue,
                        nextDue,
                        token);

                    var created = await itemWriter.CreateInTransactionAsync(
                        connection,
                        transaction,
                        collector,
                        new ItemDraft
                        {
                            ItemType = "task",
                            Text = definition.Template.Text,
                            Tags = definition.Template.TagsJson,
                            Priority = definition.Template.Priority,
                            BizType = definition.Template.BizType,
                            DueAt = FormatTimestamp(settlement.DueAt),
                            RemindAt = remindAt,
                        },
                        token);

                    if (settlement.SkippedPeriods > 0)
                    {
                        await itemWriter.AppendTimelineInTransactionAsync(
                            connection,
                            transaction,
                            collector,
                            created.Id,
                            new TimelineAppendRequest(
                                "note",
                                $"结算跳过 {settlement.SkippedPeriods} 期"),
                            token);
                    }

                    // R-2 / M6：补生成任务的 due 严格早于结算时刻时，在同一事务
                    // 预写 due 与 preparation 台账，避免首次扫描立即发出过期提醒。
                    // due 恰好等于 now 时不抑制 due；跨多期且 preparation 已过期时
                    // 仍保持原有 preparation 抑制。任务的 due_at/remind_at 一字不改。
                    var suppressed = 0;
                    if (settlement.DueAt < now)
                    {
                        if (await ReminderLedger.PreWriteFiredAsync(
                                connection,
                                transaction,
                                created.Id,
                                "due",
                                created.DueAt,
                                changedAt,
                                token))
                        {
                            suppressed++;
                        }
                    }

                    if (!string.IsNullOrEmpty(remindAt))
                    {
                        var remind = ParseTimestamp(remindAt, "remind_at");
                        if (remind < now && (settlement.DueAt < now || settlement.SkippedPeriods > 0))
                        {
                            if (await ReminderLedger.PreWriteFiredAsync(
                                    connection,
                                    transaction,
                                    created.Id,
                                    "remind",
                                    remindAt,
                                    changedAt,
                                    token))
                            {
                                suppressed++;
                            }
                        }
                    }

                    return new SettledOccurrence(created, settlement.SkippedPeriods, suppressed);
                }, cancellationToken);

                if (outcome is null)
                {
                    continue;
                }

                generated.Add(outcome.Item);
                skippedTotal += outcome.SkippedPeriods;
                suppressedTotal += outcome.SuppressedReminderCount;
            }

            return new RecurrenceSettlementResult(
                generated.Count,
                skippedTotal,
                suppressedTotal,
                generated);
        }
        finally
        {
            SettlementGate.Release();
        }
    }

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
                _ = SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction, collector);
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

    private static void RecordRecurrenceCreate(ReplicationCollector collector, Recurrence recurrence)
    {
        collector.AddRegister(
            "recurrences",
            recurrence.Id,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            recurrence.CreatedAt);
        RecordRecurrenceFields(collector, recurrence.Id, recurrence, recurrence.CreatedAt);
    }

    private static void RecordRecurrenceFields(
        ReplicationCollector collector,
        string recurrenceId,
        Recurrence recurrence,
        string at)
    {
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "enabled",
            "set",
            ReplicationSurface.ValueElement("recurrences", "enabled", recurrence.Enabled),
            at);
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "template",
            "set",
            ReplicationSurface.ValueElement("recurrences", "template", recurrence.Template),
            at);
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "rule",
            "set",
            ReplicationSurface.ValueElement("recurrences", "rule", recurrence.Rule),
            at);
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "lead_days",
            "set",
            ReplicationSurface.ValueElement("recurrences", "lead_days", recurrence.LeadDays),
            at);
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "next_due",
            "set",
            ReplicationSurface.ValueElement("recurrences", "next_due", recurrence.NextDue),
            at);
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            "created_at",
            "set",
            ReplicationSurface.ValueElement("recurrences", "created_at", recurrence.CreatedAt),
            at);
    }

    private static void RecordRecurrenceChanges(
        ReplicationCollector collector,
        Recurrence existing,
        Recurrence updated,
        string at)
    {
        AddChangedRecurrenceRegister(collector, existing.Id, "enabled", existing.Enabled, updated.Enabled, at);
        AddChangedRecurrenceRegister(collector, existing.Id, "template", existing.Template, updated.Template, at);
        AddChangedRecurrenceRegister(collector, existing.Id, "rule", existing.Rule, updated.Rule, at);
        AddChangedRecurrenceRegister(collector, existing.Id, "lead_days", existing.LeadDays, updated.LeadDays, at);
        AddChangedRecurrenceRegister(collector, existing.Id, "next_due", existing.NextDue, updated.NextDue, at);
        AddChangedRecurrenceRegister(collector, existing.Id, "created_at", existing.CreatedAt, updated.CreatedAt, at);
    }

    private static void AddChangedRecurrenceRegister(
        ReplicationCollector collector,
        string recurrenceId,
        string field,
        object oldValue,
        object newValue,
        string at)
    {
        if (Equals(oldValue, newValue))
        {
            return;
        }

        collector.AddRegister(
            "recurrences",
            recurrenceId,
            field,
            "set",
            ReplicationSurface.ValueElement("recurrences", field, newValue),
            at);
    }

    private static async Task<Recurrence> ReadRequiredAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string recurrenceId,
        CancellationToken cancellationToken)
    {
        return await ReadOptionalAsync(connection, transaction, recurrenceId, cancellationToken)
            ?? throw new KeyNotFoundException($"未找到周期规则 '{recurrenceId}'。");
    }

    private static async Task<Recurrence?> ReadOptionalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string recurrenceId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, enabled, template, rule, lead_days, next_due, created_at
            FROM recurrences
            WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", recurrenceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadRecurrence(reader);
    }

    private static Recurrence ReadRecurrence(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Enabled = reader.GetInt32(1),
        Template = reader.GetString(2),
        Rule = reader.GetString(3),
        LeadDays = reader.GetInt32(4),
        NextDue = reader.GetString(5),
        CreatedAt = reader.GetString(6),
    };

    private static void AddRecurrenceParameters(SqliteCommand command, Recurrence recurrence)
    {
        command.Parameters.AddWithValue("$id", recurrence.Id);
        command.Parameters.AddWithValue("$enabled", recurrence.Enabled);
        command.Parameters.AddWithValue("$template", recurrence.Template);
        command.Parameters.AddWithValue("$rule", recurrence.Rule);
        command.Parameters.AddWithValue("$leadDays", recurrence.LeadDays);
        command.Parameters.AddWithValue("$nextDue", recurrence.NextDue);
        command.Parameters.AddWithValue("$createdAt", recurrence.CreatedAt);
    }

    private static async Task InsertAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string recurrenceId,
        string field,
        string operation,
        string oldValue,
        string newValue,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', 'recurrences', $id, $field, $operation, $oldValue, $newValue, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$id", recurrenceId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SettlementPlan CalculateSettlement(
        ParsedRule rule,
        DateTimeOffset firstDue,
        DateTimeOffset now)
    {
        var latestDue = firstDue;
        var skipped = 0;
        for (var guard = 0; guard < 100_000; guard++)
        {
            var next = rule.NextAfter(latestDue);
            if (next > now)
            {
                // 日历语义：monthly:X 月中不存在该日期（如非闰 2 月 29 日）时，
                // 缺失月份只进入 skipped 计数，绝不能吞掉 latestDue 这一真实 occurrence，
                // 也不能提前生成 next 这一未来 occurrence。
                var missingMonths = rule.Kind == RuleKind.MonthlyDay
                    ? MonthsBetween(latestDue, next) - 1
                    : 0;
                var missingBeforeNextDue = latestDue < now ? missingMonths : 0;
                return new SettlementPlan(latestDue, next, skipped + missingBeforeNextDue);
            }

            latestDue = next;
            skipped++;
        }

        throw new InvalidOperationException("周期规则跨度过大，无法安全结算。");
    }

    private static int MonthsBetween(DateTimeOffset from, DateTimeOffset to) =>
        (to.Year * 12 + to.Month) - (from.Year * 12 + from.Month);

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(ChinaOffset)
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string FormatTimestamp(DateTimeOffset value) => value
        .ToOffset(ChinaOffset)
        .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("next_due 不能为空。", parameterName);
        }

        if (ExplicitOffset.IsMatch(value))
        {
            if (DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces,
                    out var withOffset))
            {
                return withOffset.ToOffset(ChinaOffset);
            }
        }
        else if (DateTime.TryParse(
                     value,
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.AllowWhiteSpaces,
                     out var local))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), ChinaOffset);
        }

        throw new ArgumentException("next_due 必须为合法时间。", parameterName);
    }

    private static string NewRecurrenceId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> suffix = stackalloc char[5];
        for (var index = 0; index < suffix.Length; index++)
        {
            suffix[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return $"rec-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{new string(suffix)}";
    }

    private sealed record ValidatedDefinition(
        TemplateDefinition Template,
        string TemplateJson,
        ParsedRule Rule,
        int LeadDays,
        DateTimeOffset NextDue)
    {
        public static ValidatedDefinition Create(
            string template,
            string rule,
            int leadDays,
            string nextDue)
        {
            if (leadDays < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(leadDays), "lead_days 不能小于 0。");
            }

            var parsedTemplate = TemplateDefinition.Parse(template);
            var parsedRule = ParsedRule.Parse(rule);
            var parsedNextDue = ParseTimestamp(nextDue, nameof(nextDue));
            if (!parsedRule.Matches(parsedNextDue))
            {
                throw new ArgumentException("next_due 与 rule 不匹配。", nameof(nextDue));
            }

            return new ValidatedDefinition(
                parsedTemplate,
                parsedTemplate.ToJson(),
                parsedRule,
                leadDays,
                parsedNextDue);
        }
    }

    private sealed record TemplateDefinition(
        string Text,
        string BizType,
        string Priority,
        string TagsJson)
    {
        private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
        {
            "text", "biz_type", "priority", "tags",
        };

        public static TemplateDefinition Parse(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw InvalidTemplate();
            }

            try
            {
                using var document = JsonDocument.Parse(value);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || root.EnumerateObject().Any(property => !AllowedFields.Contains(property.Name)))
                {
                    throw InvalidTemplate();
                }

                var text = GetString(root, "text");
                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new ArgumentException("template.text 不能为空。", nameof(value));
                }

                var tags = root.TryGetProperty("tags", out var tagsValue) ? tagsValue : default;
                if (tags.ValueKind != JsonValueKind.Undefined
                    && (tags.ValueKind != JsonValueKind.Array
                        || tags.EnumerateArray().Any(tag => tag.ValueKind != JsonValueKind.String)))
                {
                    throw new ArgumentException("template.tags 必须为字符串数组。", nameof(value));
                }

                var priority = GetString(root, "priority");
                if (!string.IsNullOrWhiteSpace(priority)
                    && priority is not "督办" and not "跟进" and not "记录")
                {
                    throw new ArgumentException("template.priority 必须为督办、跟进、记录或空。", nameof(value));
                }

                return new TemplateDefinition(
                    text.Trim(),
                    GetString(root, "biz_type"),
                    priority,
                    tags.ValueKind == JsonValueKind.Array ? tags.GetRawText() : "[]");
            }
            catch (JsonException)
            {
                throw InvalidTemplate();
            }
        }

        public string ToJson() => JsonSerializer.Serialize(new
        {
            text = Text,
            biz_type = BizType,
            priority = Priority,
            tags = JsonSerializer.Deserialize<JsonElement>(TagsJson),
        });

        private static string GetString(JsonElement root, string propertyName)
        {
            if (!root.TryGetProperty(propertyName, out var value))
            {
                return "";
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"template.{propertyName} 必须为字符串。", nameof(root));
            }

            return value.GetString()?.Trim() ?? "";
        }

        private static ArgumentException InvalidTemplate() =>
            new("template 必须为仅含 text/biz_type/priority/tags 的 JSON 对象。", "template");
    }

    private sealed record ParsedRule(RuleKind Kind, DayOfWeek? Weekday, int? DayOfMonth)
    {
        private static readonly IReadOnlyDictionary<string, DayOfWeek> Weekdays =
            new Dictionary<string, DayOfWeek>(StringComparer.Ordinal)
            {
                ["MON"] = DayOfWeek.Monday,
                ["TUE"] = DayOfWeek.Tuesday,
                ["WED"] = DayOfWeek.Wednesday,
                ["THU"] = DayOfWeek.Thursday,
                ["FRI"] = DayOfWeek.Friday,
                ["SAT"] = DayOfWeek.Saturday,
                ["SUN"] = DayOfWeek.Sunday,
            };

        public string Text => Kind switch
        {
            RuleKind.Weekly => $"weekly:{Weekdays.Single(pair => pair.Value == Weekday).Key}",
            RuleKind.MonthlyDay => $"monthly:{DayOfMonth}",
            RuleKind.MonthlyLastWeekday => $"monthly:last-{Weekdays.Single(pair => pair.Value == Weekday).Key}",
            _ => throw new ArgumentOutOfRangeException(),
        };

        public static ParsedRule Parse(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw InvalidRule();
            }

            if (value.StartsWith("weekly:", StringComparison.Ordinal)
                && Weekdays.TryGetValue(value["weekly:".Length..], out var weeklyDay))
            {
                return new ParsedRule(RuleKind.Weekly, weeklyDay, null);
            }

            if (value.StartsWith("monthly:last-", StringComparison.Ordinal)
                && Weekdays.TryGetValue(value["monthly:last-".Length..], out var lastDay))
            {
                return new ParsedRule(RuleKind.MonthlyLastWeekday, lastDay, null);
            }

            if (value.StartsWith("monthly:", StringComparison.Ordinal)
                && int.TryParse(
                    value["monthly:".Length..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var day)
                && day is >= 1 and <= 31)
            {
                return new ParsedRule(RuleKind.MonthlyDay, null, day);
            }

            throw InvalidRule();
        }

        private static ArgumentException InvalidRule() => new(
            "rule 仅支持 weekly:MON…SUN、monthly:1…31、monthly:last-MON…SUN。",
            "rule");

        public bool Matches(DateTimeOffset value) => Kind switch
        {
            RuleKind.Weekly => value.DayOfWeek == Weekday,
            RuleKind.MonthlyDay => value.Day == DayOfMonth,
            RuleKind.MonthlyLastWeekday => value.DayOfWeek == Weekday
                && value.AddDays(7).Month != value.Month,
            _ => false,
        };

        public DateTimeOffset NextAfter(DateTimeOffset value)
        {
            if (Kind == RuleKind.Weekly)
            {
                var delta = ((int)Weekday!.Value - (int)value.DayOfWeek + 7) % 7;
                return value.AddDays(delta == 0 ? 7 : delta);
            }

            var cursor = new DateTime(value.Year, value.Month, 1).AddMonths(1);
            for (var guard = 0; guard < 1_200; guard++, cursor = cursor.AddMonths(1))
            {
                int day;
                if (Kind == RuleKind.MonthlyDay)
                {
                    if (DayOfMonth > DateTime.DaysInMonth(cursor.Year, cursor.Month))
                    {
                        continue;
                    }

                    day = DayOfMonth!.Value;
                }
                else
                {
                    day = LastWeekdayOfMonth(cursor.Year, cursor.Month, Weekday!.Value);
                }

                return new DateTimeOffset(
                    cursor.Year,
                    cursor.Month,
                    day,
                    value.Hour,
                    value.Minute,
                    value.Second,
                    value.Millisecond,
                    value.Offset);
            }

            throw new InvalidOperationException("无法计算周期规则的下一期。");
        }

        private static int LastWeekdayOfMonth(int year, int month, DayOfWeek weekday)
        {
            var last = new DateTime(year, month, DateTime.DaysInMonth(year, month));
            var difference = ((int)last.DayOfWeek - (int)weekday + 7) % 7;
            return last.Day - difference;
        }
    }

    private enum RuleKind
    {
        Weekly,
        MonthlyDay,
        MonthlyLastWeekday,
    }

    private sealed record SettlementPlan(
        DateTimeOffset DueAt,
        DateTimeOffset NextDue,
        int SkippedPeriods);

    private sealed record SettledOccurrence(
        SiteItem Item,
        int SkippedPeriods,
        int SuppressedReminderCount);
}
