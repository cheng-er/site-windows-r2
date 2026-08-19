using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// B1 的唯一写入口。进程内互斥与 SQLite IMMEDIATE 事务共同防止并发写损坏；
/// 读连接仍可通过 WAL 并行读取最后一个已提交快照。
/// </summary>
internal sealed class SqliteItemWriter(SqliteConnectionFactory connections) : IItemWriter
{
    private static readonly string[] ItemColumns = ItemSurface.AllColumns.ToArray();

    /// <summary>CR-031：设计 31 §5.1 的 items 冻结复制面（单一来源 ItemSurface）。</summary>
    private static readonly HashSet<string> ReplicatedItemFieldSet = new(ItemSurface.ReplicatedFields, StringComparer.Ordinal);

    private static readonly HashSet<string> ItemTypes = new(StringComparer.Ordinal)
    {
        "issue", "task", "note",
    };

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        "未处理", "跟进中", "已闭环",
    };

    private static readonly HashSet<string> Priorities = new(StringComparer.Ordinal)
    {
        "督办", "跟进", "记录",
    };

    private static readonly HashSet<string> IssueCategories = new(StringComparer.Ordinal)
    {
        "安全", "质量", "进度", "协调",
    };

    private static readonly HashSet<string> Severities = new(StringComparer.Ordinal)
    {
        "一般", "较大", "重大",
    };

    /// <summary>
    /// CR-100（用户 2026-08-17：「闭环也不必必须输入闭环情况」）：闭环说明留空时的默认文案。
    /// 与同步侧的「手机端已闭环（未填写说明）」同一思路——写入口负责补，
    /// 这样 <c>ValidateValues</c>「已闭环行必须有 result」这条不变量仍然成立，
    /// 档案页与日报也不会出现没有措辞的空行。
    /// </summary>
    internal const string DefaultClosureResult = "已闭环";

    private static readonly HashSet<string> PatchableFields = new(StringComparer.Ordinal)
    {
        // 04 §四通用层
        "text", "photos", "site_area", "linked_node", "tags",
        // 04 §四闭环层；remind_at 是 03/CR-007 与本次 B1 指令明确追加的同构字段。
        "status", "due_at", "remind_at", "priority", "assigner", "next_action", "next_steps", "needs_report", "result",
        // issue 专属
        "category", "severity", "rectify_photos",
        // task 专属
        "biz_type", "source_kind", "planned_date",
    };

    private static readonly HashSet<string> DerivedTimestampFields = new(StringComparer.Ordinal)
    {
        "due_updated_at", "remind_updated_at",
    };

    private static readonly HashSet<string> TimelineAppendActions = new(StringComparer.Ordinal)
    {
        "append_text", "append_photo", "note",
    };

    private static readonly string ItemSelect = $"SELECT {ItemSurface.SelectClause} FROM items";

    public Task<SiteItem> CreateAsync(
        ItemDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        return ExecuteWriteAsync(
            (connection, transaction, collector, token) =>
                CreateInTransactionAsync(connection, transaction, collector, draft, token),
            cancellationToken);
    }

    internal async Task<SiteItem> CreateInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        ItemDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(draft);

        var at = Now();
        var values = CreateValues(draft, at);
        // Create owns the target record id, so both attachment buckets must live under that
        // record's canonical dated directory.  Validate before any insert/outbox write.
        ValidateCanonicalPhotoElements(values, "photos", requireOwnRecordId: true);
        ValidateCanonicalPhotoElements(values, "rectify_photos", requireOwnRecordId: true);
        await InsertItemAsync(connection, transaction, values, cancellationToken);
        RecordItemCreate(collector, values, at);
        await InsertTimelineAsync(
            connection,
            transaction,
            collector,
            GetString(values, "id"),
            at,
            "create",
            GetString(values, "text"),
            cancellationToken);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "items",
            GetString(values, "id"),
            "",
            "create",
            "",
            CreateAuditSummary(values),
            cancellationToken);

        var createEmitted = ShouldEmitCreate(values);
        if (createEmitted)
        {
            await InsertOutboxAsync(
                connection,
                transaction,
                at,
                "create",
                GetString(values, "id"),
                JsonSerializer.Serialize(new
                {
                    text = GetString(values, "text"),
                    item_type = GetString(values, "item_type"),
                    canonical_type = GetString(values, "canonical_type"),
                    status = GetString(values, "status"),
                    canonical_status = GetString(values, "canonical_status"),
                    category = GetString(values, "category"),
                    // The wire holds arrays, not JSON-encoded strings.  Presence is required
                    // for a pure-photo create so Android can persist a completed remote
                    // attachment instead of treating the empty text as malformed.
                    photos = JsonSerializer.Deserialize<JsonElement>(GetString(values, "photos")),
                    rectify_photos = JsonSerializer.Deserialize<JsonElement>(GetString(values, "rectify_photos")),
                    business_date = GetString(values, "business_date"),
                    created_at = GetString(values, "created_at"),
                    created_by = GetString(values, "created_by"),
                    created_at_ms = GetInt64(values, "created_at_ms"),
                    updated_at = GetString(values, "updated_at"),
                    updated_at_ms = GetInt64(values, "updated_at_ms"),
                    status_updated_at_ms = GetInt64(values, "status_updated_at_ms"),
                    due_at = GetString(values, "due_at"),
                    due_at_ms = EpochMillisOrNull(GetString(values, "due_at")),
                    remind_at = GetString(values, "remind_at"),
                    remind_at_ms = EpochMillisOrNull(GetString(values, "remind_at")),
                    due_updated_at = GetString(values, "due_updated_at"),
                    due_updated_at_ms = GetInt64(values, "due_updated_at_ms"),
                    remind_updated_at = GetString(values, "remind_updated_at"),
                    remind_updated_at_ms = GetInt64(values, "remind_updated_at_ms"),
                }),
                cancellationToken);
        }

        if (string.Equals(GetString(values, "status"), "已闭环", StringComparison.Ordinal)
            && (createEmitted
                || await HasPhoneCounterpartAsync(connection, transaction, values, cancellationToken)))
        {
            await InsertOutboxAsync(
                connection,
                transaction,
                at,
                "close",
                GetDownlinkTargetId(values),
                JsonSerializer.Serialize(new
                {
                    closed_at = GetString(values, "closed_at"),
                    closed_at_ms = GetInt64(values, "closed_at_ms"),
                    result = GetString(values, "result"),
                    canonical_status = GetString(values, "canonical_status"),
                }),
                cancellationToken);
        }

        return await ReadItemAsync(
            connection,
            transaction,
            GetString(values, "id"),
            cancellationToken);
    }

    public Task<SiteItem> PatchAsync(
        string itemId,
        ItemPatch patch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(patch.Fields);
        if (patch.Fields.Count == 0)
        {
            throw new ArgumentException("PATCH 至少需要一个字段。", nameof(patch));
        }
        if (patch.Fields.Keys.Any(field => string.Equals(field, "item_type", StringComparison.Ordinal)
            || string.Equals(field, "canonical_type", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "Canonical record type is immutable for an existing item id; use PromoteAsync to create a new WORK_TASK relation.");
        }

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            EnsureMutable(existing);

            if (string.Equals(existing.Status, "已闭环", StringComparison.Ordinal)
                && patch.Fields.ContainsKey("next_steps"))
            {
                throw new InvalidOperationException("已闭环事项不能修改下一步分条。");
            }

            var values = ToValues(existing);
            var changes = new List<FieldChange>();
            var fieldsToPersist = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (field, rawValue) in patch.Fields)
            {
                ValidatePatchField(field);
                var newValue = ConvertPatchValue(field, rawValue);
                if (string.Equals(field, "text", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace((string)newValue))
                    {
                        throw new ArgumentException("追加文本不能为空。", nameof(patch));
                    }

                    changes.Add(new FieldChange(field, "", (string)newValue, IsTextAppend: true));
                    continue;
                }

                var oldValue = values[field];
                if (ValuesEqual(oldValue, newValue))
                {
                    continue;
                }

                values[field] = newValue;
                changes.Add(new FieldChange(field, ToAuditValue(oldValue), ToAuditValue(newValue)));
                fieldsToPersist.Add(field);
            }

            if (changes.Count == 0)
            {
                throw new ArgumentException("PATCH 未包含实际变更。", nameof(patch));
            }

            EnsureTypeSpecificPatchFields(values, changes);

            // Keep the legacy PATCH validation contract deterministic before refusing the
            // lifecycle bypass.  For example, a missing close result and an invalid legacy
            // status remain ArgumentException validation failures; a fully valid terminal
            // mutation is then rejected because only CloseAsync may perform that transition.
            if (changes.Any(change => string.Equals(change.Field, "status", StringComparison.Ordinal)
                    && CanonicalItemContract.IsTerminal(CanonicalItemContract.NormalizeStatus(GetString(values, "status")))))
            {
                ValidateValues(values);
                throw new InvalidOperationException("终态 lifecycle 必须调用 CloseAsync，不能通过普通 PATCH 绕过闭环约束。");
            }

            var at = Now();
            var oldStatus = existing.Status;
            var newStatus = GetString(values, "status");
            if (string.Equals(oldStatus, "已闭环", StringComparison.Ordinal)
                && !string.Equals(newStatus, "已闭环", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("已闭环事项不可重新打开。");
            }

            var closing = !string.Equals(oldStatus, "已闭环", StringComparison.Ordinal)
                && string.Equals(newStatus, "已闭环", StringComparison.Ordinal);
            var pendingDecisionCleared = false;
            if (closing)
            {
                // CR-100：闭环说明不再必填，留空落默认文案（ValidateValues 的"已闭环必须有 result"
                // 仍是安全网，只是现在由写入口负责把它填上，而不是把用户拦下来）。
                if (string.IsNullOrWhiteSpace(GetString(values, "result")))
                {
                    values["result"] = DefaultClosureResult;
                }

                var incompleteSteps = CountIncompleteSteps(values);
                if (incompleteSteps > 0)
                {
                    throw new InvalidOperationException($"还有 {incompleteSteps} 条下一步未完成");
                }

                values["closed_at"] = at;
                values["closed_at_ms"] = EpochMillis(at);
                values["closed_by"] = "pc";
                fieldsToPersist.Add("closed_at");
                fieldsToPersist.Add("closed_at_ms");
                fieldsToPersist.Add("closed_by");

                if (GetInt32(values, "pending_decision") != 0)
                {
                    var oldPendingDecision = GetInt32(values, "pending_decision");
                    values["pending_decision"] = 0;
                    fieldsToPersist.Add("pending_decision");
                    changes.Add(new FieldChange(
                        "pending_decision",
                        oldPendingDecision.ToString(CultureInfo.InvariantCulture),
                        "0",
                        IsAutomatic: true));
                    pendingDecisionCleared = true;
                }
            }

            var dueChanged = changes.Any(change => string.Equals(change.Field, "due_at", StringComparison.Ordinal));
            if (dueChanged)
            {
                values["due_updated_at"] = at;
                values["due_updated_at_ms"] = NextTimeVersion(existing.DueUpdatedAtMillis, at);
                fieldsToPersist.Add("due_updated_at");
                fieldsToPersist.Add("due_updated_at_ms");
            }

            var remindChanged = changes.Any(change => string.Equals(change.Field, "remind_at", StringComparison.Ordinal));
            if (remindChanged)
            {
                values["remind_updated_at"] = at;
                values["remind_updated_at_ms"] = NextTimeVersion(existing.RemindUpdatedAtMillis, at);
                fieldsToPersist.Add("remind_updated_at");
                fieldsToPersist.Add("remind_updated_at_ms");
            }

            if (changes.Any(change => string.Equals(change.Field, "status", StringComparison.Ordinal)))
            {
                values["canonical_status"] = CanonicalItemContract.NormalizeStatus(GetString(values, "status"));
                values["status_updated_at_ms"] = NextStatusVersion(existing.StatusUpdatedAtMillis, at);
                fieldsToPersist.Add("canonical_status");
                fieldsToPersist.Add("status_updated_at_ms");
            }

            ValidateValues(values);
            if (fieldsToPersist.Contains("photos"))
            {
                ValidateCanonicalPhotoElements(values, "photos", requireOwnRecordId: true);
            }

            values["updated_at"] = at;
            values["updated_at_ms"] = EpochMillis(at);
            values["sync_rev"] = existing.SyncRev + 1;
            fieldsToPersist.Add("updated_at");
            fieldsToPersist.Add("updated_at_ms");
            fieldsToPersist.Add("sync_rev");
            await UpdateItemAsync(connection, transaction, itemId, values, fieldsToPersist, token);

            // CR-031：只记录实际变化的冻结复制字段；派生戳与 v1 兼容字段不产操作。
            foreach (var field in fieldsToPersist)
            {
                if (!ReplicatedItemFieldSet.Contains(field))
                {
                    continue;
                }

                collector.AddRegister(
                    "items",
                    itemId,
                    field,
                    "set",
                    ReplicationSurface.ValueElement("items", field, values[field]),
                    at);
            }

            foreach (var change in changes)
            {
                await InsertEditLogAsync(
                    connection,
                    transaction,
                    at,
                    change.IsTextAppend ? "timeline" : "items",
                    itemId,
                    change.Field,
                    change.IsTextAppend ? "append" : "update",
                    change.OldValue,
                    change.NewValue,
                    token);
            }

            foreach (var change in changes)
            {
                if (change.IsAutomatic && string.Equals(change.Field, "pending_decision", StringComparison.Ordinal))
                {
                    continue;
                }

                var (action, content) = DescribeTimelineChange(change, pendingDecisionCleared);
                await InsertTimelineAsync(connection, transaction, collector, itemId, at, action, content, token);
            }

            if (dueChanged && IsClosureItem(values))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "due",
                    GetDownlinkTargetId(values),
                    JsonSerializer.Serialize(new
                    {
                        due_at = string.IsNullOrWhiteSpace(GetString(values, "due_at")) ? null : GetString(values, "due_at"),
                        due_at_ms = EpochMillisOrNull(GetString(values, "due_at")),
                        due_updated_at = GetString(values, "due_updated_at"),
                        due_updated_at_ms = GetInt64(values, "due_updated_at_ms"),
                    }),
                    token);
            }

            if (remindChanged && IsClosureItem(values))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "remind",
                    GetDownlinkTargetId(values),
                    JsonSerializer.Serialize(new
                    {
                        remind_at = string.IsNullOrWhiteSpace(GetString(values, "remind_at")) ? null : GetString(values, "remind_at"),
                        remind_at_ms = EpochMillisOrNull(GetString(values, "remind_at")),
                        remind_updated_at = GetString(values, "remind_updated_at"),
                        remind_updated_at_ms = GetInt64(values, "remind_updated_at_ms"),
                    }),
                    token);
            }

            return await ReadItemAsync(connection, transaction, itemId, token);
        }, cancellationToken);
    }

    public Task<SiteItem> SetStepDoneAsync(
        string itemId,
        int stepIndex,
        bool done,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        if (stepIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stepIndex));
        }

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            EnsureMutable(existing);
            if (existing.ItemType is not "issue" and not "task")
            {
                throw new InvalidOperationException("只有 issue/task 支持下一步分条。");
            }

            if (string.Equals(existing.Status, "已闭环", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("已闭环事项不能修改下一步分条。");
            }

            var steps = ParseNextSteps(existing.NextSteps);
            if (stepIndex >= steps.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(stepIndex));
            }

            var nextDone = done ? 1 : 0;
            if (steps[stepIndex].Done == nextDone)
            {
                return existing;
            }

            var at = Now();
            var oldSteps = existing.NextSteps;
            var changedStep = steps[stepIndex] with { Done = nextDone, DoneAt = done ? at : "" };
            steps[stepIndex] = changedStep;
            var values = ToValues(existing);
            values["next_steps"] = SerializeNextSteps(steps);
            values["updated_at"] = at;
            values["sync_rev"] = existing.SyncRev + 1;
            await UpdateItemAsync(
                connection,
                transaction,
                itemId,
                values,
                new[] { "next_steps", "updated_at", "sync_rev" },
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                itemId,
                "next_steps",
                "update",
                oldSteps,
                GetString(values, "next_steps"),
                token);
            var completed = steps.Count(step => step.Done == 1);
            var content = done
                ? $"下一步完成：{changedStep.Text}（{completed}/{steps.Count}）"
                : $"取消勾选：{changedStep.Text}";
            collector.AddRegister(
                "items",
                itemId,
                "next_steps",
                "set",
                ReplicationSurface.ValueElement("items", "next_steps", GetString(values, "next_steps")),
                at);
            await InsertTimelineAsync(connection, transaction, collector, itemId, at, "note", content, token);
            return await ReadItemAsync(connection, transaction, itemId, token);
        }, cancellationToken);
    }

    /// <summary>
    /// CR-100：待补全队列的「不补全」。只动本地列 <c>completion_ignored</c>，
    /// 不碰 sync_rev / updated_at_ms，也不进 outbox —— 手机端没有这个概念，
    /// 让它抬高同步版本只会制造无意义的上行。审计仍然记一笔，便于回溯谁按的。
    /// </summary>
    public Task<SiteItem> SetCompletionIgnoredAsync(
        string itemId,
        bool ignored,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            var next = ignored ? 1 : 0;
            if (existing.CompletionIgnored == next)
            {
                return existing;
            }

            var at = Now();
            var values = ToValues(existing);
            values["completion_ignored"] = next;
            await UpdateItemAsync(connection, transaction, itemId, values, ["completion_ignored"], token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                itemId,
                "completion_ignored",
                "update",
                existing.CompletionIgnored.ToString(CultureInfo.InvariantCulture),
                next.ToString(CultureInfo.InvariantCulture),
                token);
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                itemId,
                at,
                "note",
                ignored ? "标记为不需要补全" : "重新纳入待补全",
                token);
            return await ReadItemAsync(connection, transaction, itemId, token);
        }, cancellationToken);
    }

    public Task<SiteItem> SetLifecycleStatusAsync(
        string itemId,
        string canonicalStatus,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var normalized = CanonicalItemContract.NormalizeStatus(canonicalStatus);
        if (CanonicalItemContract.IsTerminal(normalized))
        {
            throw new InvalidOperationException("已闭环必须调用 CloseAsync，不能通过普通状态修改绕过闭环约束。");
        }

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            EnsureMutable(existing);
            var canonicalType = EffectiveCanonicalType(existing);
            if (!CanonicalItemContract.IsClosureType(canonicalType))
            {
                throw new InvalidOperationException("只有问题和待办支持 lifecycle 状态修改。");
            }

            var current = EffectiveCanonicalStatus(existing);
            if (CanonicalItemContract.IsTerminal(current))
            {
                throw new InvalidOperationException("事项已闭环，不能重新打开或修改 lifecycle。");
            }

            if (string.Equals(current, normalized, StringComparison.Ordinal))
            {
                return existing;
            }

            var at = Now();
            var values = ToValues(existing);
            var statusUpdatedAtMillis = NextStatusVersion(existing.StatusUpdatedAtMillis, at);
            values["status"] = CanonicalItemContract.LegacyStatus(normalized);
            values["canonical_status"] = normalized;
            values["status_updated_at_ms"] = statusUpdatedAtMillis;
            values["updated_at"] = at;
            values["updated_at_ms"] = Math.Max(EpochMillis(at), existing.UpdatedAtMillis + 1);
            values["sync_rev"] = existing.SyncRev + 1;
            var fields = new[]
            {
                "status", "canonical_status", "status_updated_at_ms", "updated_at", "updated_at_ms", "sync_rev",
            };
            await UpdateItemAsync(connection, transaction, itemId, values, fields, token);
            foreach (var field in fields)
            {
                if (ReplicatedItemFieldSet.Contains(field))
                {
                    collector.AddRegister(
                        "items",
                        itemId,
                        field,
                        "set",
                        ReplicationSurface.ValueElement("items", field, values[field]),
                        at);
                }
            }

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                itemId,
                "status",
                "update",
                existing.Status,
                GetString(values, "status"),
                token);
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                itemId,
                at,
                "status",
                $"状态：{current} → {normalized}",
                token);

            if (await HasPhoneCounterpartAsync(connection, transaction, values, token))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "status",
                    GetDownlinkTargetId(values),
                    JsonSerializer.Serialize(new
                    {
                        status = GetString(values, "status"),
                        canonical_status = normalized,
                        status_updated_at_ms = statusUpdatedAtMillis,
                    }),
                    token);
            }

            return await ReadItemAsync(connection, transaction, itemId, token);
        }, cancellationToken);
    }

    public Task<SiteItem> CloseAsync(
        string itemId,
        string result,
        CloseMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        if (mode is not CloseMode.Normal and not CloseMode.Terminate)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        // CR-100（用户 2026-08-17）：闭环说明不再必填。留空落一句默认文案，
        // 与同步侧既有的「手机端已闭环（未填写说明）」同一写法，避免档案/日报出现空白行。
        var closureResult = string.IsNullOrWhiteSpace(result) ? DefaultClosureResult : result;

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            EnsureMutable(existing);
            if (!CanonicalItemContract.IsClosureType(EffectiveCanonicalType(existing)))
            {
                throw new InvalidOperationException("只有问题和待办可以闭环。");
            }

            if (CanonicalItemContract.IsTerminal(EffectiveCanonicalStatus(existing)))
            {
                throw new InvalidOperationException("事项已闭环。");
            }

            var at = Now();
            var incompleteSteps = CountIncompleteSteps(ToValues(existing));
            if (mode == CloseMode.Normal && incompleteSteps > 0)
            {
                throw new InvalidOperationException($"还有 {incompleteSteps} 条下一步未完成");
            }

            var statusUpdatedAtMillis = NextStatusVersion(existing.StatusUpdatedAtMillis, at);
            var values = ToValues(existing);
            values["status"] = "已闭环";
            // CR-099（契约 v2）：状态定版三值，「终止」不是一个状态而是**闭环模式**——它的实质是
            // 绕过"还有 N 条下一步未完成"这条硬拦。两种模式都落 DONE；终止这件事记在时间线与 result 里。
            values["canonical_status"] = "DONE";
            values["result"] = closureResult;
            values["closed_at"] = at;
            values["closed_at_ms"] = statusUpdatedAtMillis;
            values["closed_by"] = "pc";
            values["updated_at"] = at;
            values["updated_at_ms"] = Math.Max(EpochMillis(at), existing.UpdatedAtMillis + 1);
            values["status_updated_at_ms"] = statusUpdatedAtMillis;
            values["sync_rev"] = existing.SyncRev + 1;
            var pendingDecisionCleared = existing.PendingDecision != 0;
            if (pendingDecisionCleared)
            {
                values["pending_decision"] = 0;
            }

            ValidateValues(values);
            var fields = new List<string>
            {
                "status", "canonical_status", "result", "closed_at", "closed_at_ms", "closed_by", "status_updated_at_ms",
                "updated_at", "updated_at_ms", "sync_rev",
            };
            if (pendingDecisionCleared)
            {
                fields.Add("pending_decision");
            }

            await UpdateItemAsync(connection, transaction, itemId, values, fields, token);

            // CR-031：闭环整组字段同批落 shadow（pending_decision 若被自动清除也一并记录）。
            foreach (var field in fields)
            {
                if (!ReplicatedItemFieldSet.Contains(field))
                {
                    continue;
                }

                collector.AddRegister(
                    "items",
                    itemId,
                    field,
                    "set",
                    ReplicationSurface.ValueElement("items", field, values[field]),
                    at);
            }

            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                itemId,
                "status",
                "update",
                existing.Status,
                "已闭环",
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                itemId,
                "result",
                "update",
                existing.Result,
                closureResult,
                token);
            if (pendingDecisionCleared)
            {
                await InsertEditLogAsync(
                    connection,
                    transaction,
                    at,
                    "items",
                    itemId,
                    "pending_decision",
                    "update",
                    existing.PendingDecision.ToString(CultureInfo.InvariantCulture),
                    "0",
                    token);
            }

            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                itemId,
                at,
                "status",
                mode == CloseMode.Terminate
                    ? $"终止闭环（含 {incompleteSteps} 条未完成下一步）"
                    : pendingDecisionCleared
                        ? "正常闭环；已清除待决策标记"
                        : "正常闭环",
                token);
            if (await HasPhoneCounterpartAsync(connection, transaction, values, token))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "close",
                    GetDownlinkTargetId(values),
                    JsonSerializer.Serialize(new
                    {
                        closed_at = GetString(values, "closed_at"),
                        closed_at_ms = GetInt64(values, "closed_at_ms"),
                        result = GetString(values, "result"),
                        canonical_status = GetString(values, "canonical_status"),
                        status_updated_at_ms = GetInt64(values, "status_updated_at_ms"),
                    }),
                    token);
            }

            return await ReadItemAsync(connection, transaction, itemId, token);
        }, cancellationToken);
    }

    public Task<SiteItem> DeleteAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            var mobileItemId = GetDownlinkTargetId(existing);
            var existingMobileTombstone = await MobileTombstoneStore.ReadAsync(
                connection,
                transaction,
                mobileItemId,
                token);

            // A repeated delete is a successful no-op only when this row was actually deleted
            // through the mobile-delete path. Promotion archives intentionally have no mobile
            // tombstone and must remain distinguishable from a product delete.
            if (existing.Archived != 0)
            {
                if (existingMobileTombstone is not null)
                {
                    return existing;
                }

                if (!string.IsNullOrWhiteSpace(existing.PromotedTo))
                {
                    throw new InvalidOperationException("该记录因升格归档，不能作为删除重复处理。");
                }

                throw new InvalidOperationException("该记录已归档但没有 mobile tombstone，无法确认删除语义。");
            }

            var canonicalType = string.IsNullOrWhiteSpace(existing.CanonicalType)
                ? CanonicalItemContract.TypeForLegacyRow(existing.ItemType)
                : CanonicalItemContract.NormalizeType(existing.CanonicalType);
            if (!CanonicalItemContract.Types.Contains(canonicalType))
            {
                throw new InvalidOperationException("只有共同五类型记录可以删除。");
            }

            var requestedAt = Now();
            // A same-millisecond local edit followed by delete must produce a strictly newer
            // tombstone.  Receivers intentionally reject delete <= live.updated_at_ms, so using
            // wall-clock time alone would make a locally accepted delete permanently stale.
            var deletedAtMillis = Math.Max(EpochMillis(requestedAt), existing.UpdatedAtMillis + 1);
            var at = FormatEpochMillis(deletedAtMillis);

            // The mobile tombstone is written first. All following cleanup/archive work shares
            // this transaction, so a crash cannot leave a revivable record with a successful
            // delete audit/outbox entry.
            await MobileTombstoneStore.UpsertGreatestAsync(
                connection,
                transaction,
                new MobileTombstone(mobileItemId, existing.Id, deletedAtMillis, "pc", canonicalType),
                token);
            await MobileTombstoneStore.UpsertC2CItemMarkerAsync(
                connection,
                transaction,
                existing.Id,
                at,
                "pc",
                token);

            var values = ToValues(existing);
            values["archived"] = 1;
            values["updated_at"] = at;
            values["updated_at_ms"] = deletedAtMillis;
            values["sync_rev"] = existing.SyncRev + 1;
            await UpdateItemAsync(
                connection,
                transaction,
                existing.Id,
                values,
                ["archived", "updated_at", "updated_at_ms", "sync_rev"],
                token);

            // C2C uses its own causal stream. Record an entity delete rather than overloading
            // mobile epoch values as replication versions; domain application will preserve the
            // archived row and its timeline/audit references on peer devices.
            collector.AddRegister(
                "items",
                existing.Id,
                "$entity",
                "delete",
                JsonSerializer.SerializeToElement((object?)null),
                at);
            await DeleteReminderFiredAsync(connection, transaction, existing.Id, token);
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                existing.Id,
                at,
                "delete",
                "电脑端删除（已保留审计归档）",
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                existing.Id,
                "archived",
                "delete",
                "0",
                "1",
                token);

            if (await HasPhoneCounterpartAsync(connection, transaction, values, token))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "delete",
                    mobileItemId,
                    JsonSerializer.Serialize(new
                    {
                        deleted_at = at,
                        deleted_at_ms = deletedAtMillis,
                        origin = "pc",
                        last_known_type = canonicalType,
                    }),
                    token);
            }

            return await ReadItemAsync(connection, transaction, existing.Id, token);
        }, cancellationToken);
    }

    public Task<TimelineEntry> AppendTimelineAsync(
        string itemId,
        TimelineAppendRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateTimelineAppend(itemId, request);

        return ExecuteWriteAsync(
            (connection, transaction, collector, token) =>
                AppendTimelineInTransactionAsync(connection, transaction, collector, itemId, request, token),
            cancellationToken);
    }

    internal async Task<TimelineEntry> AppendTimelineInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        string itemId,
        TimelineAppendRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(collector);
        ValidateTimelineAppend(itemId, request);

        var existing = await ReadItemAsync(connection, transaction, itemId, cancellationToken);
        EnsureMutable(existing);
        var at = Now();
        var values = ToValues(existing);
        values["updated_at"] = at;
        values["sync_rev"] = existing.SyncRev + 1;
        await UpdateItemAsync(
            connection,
            transaction,
            itemId,
            values,
            new[] { "updated_at", "sync_rev" },
            cancellationToken);
        var entry = await InsertTimelineAsync(
            connection,
            transaction,
            collector,
            itemId,
            at,
            request.Action,
            request.Content,
            cancellationToken);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "timeline",
            itemId,
            request.Action,
            "append",
            "",
            request.Content,
            cancellationToken);
        return entry;
    }

    private static void ValidateTimelineAppend(string itemId, TimelineAppendRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(request);
        if (!TimelineAppendActions.Contains(request.Action))
        {
            throw new ArgumentException("时间线动作仅可为 append_text、append_photo 或 note。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("时间线内容不能为空。", nameof(request));
        }
    }

    public Task<PromotionResult> PromoteAsync(
        string noteId,
        PromotionDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        ArgumentNullException.ThrowIfNull(draft);

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var source = await ReadItemAsync(connection, transaction, noteId, token);
            if (!string.Equals(source.ItemType, "note", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("只有随手记可以升格为任务。");
            }

            EnsureMutable(source);
            var at = Now();
            var taskValues = CreateValues(new ItemDraft
            {
                ItemType = "task",
                Text = source.Text,
                Photos = source.Photos,
                SiteArea = source.SiteArea,
                LinkedNode = source.LinkedNode,
                Tags = source.Tags,
                DueAt = draft.DueAt,
                RemindAt = draft.RemindAt,
                Priority = draft.Priority,
                Assigner = draft.Assigner,
                NextAction = draft.NextAction,
                NeedsReport = draft.NeedsReport,
                BizType = draft.BizType,
                SourceKind = draft.SourceKind,
                PlannedDate = draft.PlannedDate,
                // Promotion keeps the originating field record's business date.  The new task
                // has its own id/lifecycle but belongs to the same site-day context.
                BusinessDate = source.BusinessDate,
            }, at);
            taskValues["promoted_from"] = source.Id;
            // Promotion keeps completed remote references from the retained source record, so
            // its attachments are validated with the shared reference rule (record-agnostic)
            // instead of requiring the new task id inside the path.
            ValidateCanonicalPhotoElements(taskValues, "photos", requireOwnRecordId: false);
            ValidateCanonicalPhotoElements(taskValues, "rectify_photos", requireOwnRecordId: false);

            await InsertItemAsync(connection, transaction, taskValues, token);
            RecordItemCreate(collector, taskValues, at);
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                GetString(taskValues, "id"),
                at,
                "create",
                source.Text,
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                GetString(taskValues, "id"),
                "promoted_from",
                "create",
                "",
                source.Id,
                token);

            var sourceValues = ToValues(source);
            sourceValues["promoted_to"] = GetString(taskValues, "id");
            sourceValues["archived"] = 1;
            sourceValues["updated_at"] = at;
            sourceValues["sync_rev"] = source.SyncRev + 1;
            await UpdateItemAsync(
                connection,
                transaction,
                noteId,
                sourceValues,
                new[] { "promoted_to", "archived", "updated_at", "sync_rev" },
                token);
            // CR-031：源随手记的归档与指向同批记录（updated_at/sync_rev 是派生字段，不产操作）。
            collector.AddRegister(
                "items",
                noteId,
                "promoted_to",
                "set",
                ReplicationSurface.ValueElement("items", "promoted_to", GetString(sourceValues, "promoted_to")),
                at);
            collector.AddRegister(
                "items",
                noteId,
                "archived",
                "set",
                ReplicationSurface.ValueElement("items", "archived", sourceValues["archived"]),
                at);
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                noteId,
                at,
                "promote",
                $"升格为任务 {GetString(taskValues, "id")}",
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                noteId,
                "promoted_to",
                "promote",
                "",
                GetString(taskValues, "id"),
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "items",
                noteId,
                "archived",
                "update",
                "0",
                "1",
                token);

            await InsertOutboxAsync(
                connection,
                transaction,
                at,
                "promote",
                GetString(taskValues, "id"),
                JsonSerializer.Serialize(new
                {
                    from_note = GetDownlinkTargetId(source),
                    source_item_type = source.ItemType,
                    source_canonical_type = string.IsNullOrWhiteSpace(source.CanonicalType)
                        ? CanonicalItemContract.TypeForLegacyRow(source.ItemType)
                        : CanonicalItemContract.NormalizeType(source.CanonicalType),
                    item_type = GetString(taskValues, "item_type"),
                    canonical_type = GetString(taskValues, "canonical_type"),
                    canonical_status = GetString(taskValues, "canonical_status"),
                    text = source.Text,
                    // A promotion always sends the attachment fields explicitly. They are arrays
                    // rather than JSON-encoded strings, so Android can preserve remote path
                    // references and distinguish an intentional empty assertion from absence.
                    photos = JsonSerializer.Deserialize<JsonElement>(GetString(taskValues, "photos")),
                    rectify_photos = JsonSerializer.Deserialize<JsonElement>(GetString(taskValues, "rectify_photos")),
                    business_date = GetString(taskValues, "business_date"),
                    created_at = GetString(taskValues, "created_at"),
                    created_at_ms = GetInt64(taskValues, "created_at_ms"),
                    updated_at = GetString(taskValues, "updated_at"),
                    updated_at_ms = GetInt64(taskValues, "updated_at_ms"),
                    status_updated_at_ms = GetInt64(taskValues, "status_updated_at_ms"),
                    due_at = GetString(taskValues, "due_at"),
                    due_at_ms = EpochMillisOrNull(GetString(taskValues, "due_at")),
                    due_updated_at = GetString(taskValues, "due_updated_at"),
                    due_updated_at_ms = GetInt64(taskValues, "due_updated_at_ms"),
                    remind_at = GetString(taskValues, "remind_at"),
                    remind_at_ms = EpochMillisOrNull(GetString(taskValues, "remind_at")),
                    remind_updated_at = GetString(taskValues, "remind_updated_at"),
                    remind_updated_at_ms = GetInt64(taskValues, "remind_updated_at_ms"),
                }),
                token);

            return new PromotionResult(
                await ReadItemAsync(connection, transaction, noteId, token),
                await ReadItemAsync(connection, transaction, GetString(taskValues, "id"), token));
        }, cancellationToken);
    }

    private Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) =>
        SqliteWriteTransaction.RunWithReplicationAsync(connections, operation, cancellationToken);

    private static Dictionary<string, object> CreateValues(ItemDraft draft, string at)
    {
        var canonicalType = CanonicalItemContract.NormalizeType(
            string.IsNullOrWhiteSpace(draft.CanonicalType) ? draft.ItemType : draft.CanonicalType);
        var itemType = CanonicalItemContract.LegacyType(canonicalType);

        var isClosureItem = CanonicalItemContract.IsClosureType(canonicalType);
        var canonicalStatus = CanonicalItemContract.NormalizeStatus(
            string.IsNullOrWhiteSpace(draft.CanonicalStatus)
                ? (string.IsNullOrWhiteSpace(draft.Status) ? "OPEN" : draft.Status)
                : draft.CanonicalStatus);
        var status = isClosureItem ? CanonicalItemContract.LegacyStatus(canonicalStatus) : "";
        var priority = isClosureItem && string.IsNullOrWhiteSpace(draft.Priority)
            ? "跟进"
            : draft.Priority ?? "";
        var dueAt = draft.DueAt ?? "";
        var remindAt = draft.RemindAt ?? "";
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = NewPcId(),
            ["item_type"] = itemType,
            ["text"] = draft.Text ?? "",
            ["photos"] = NormalizeJsonArray(draft.Photos, "photos"),
            ["created_at"] = at,
            ["created_by"] = "pc",
            ["site_area"] = draft.SiteArea ?? "",
            ["linked_node"] = draft.LinkedNode ?? "",
            ["tags"] = NormalizeJsonArray(draft.Tags, "tags"),
            ["updated_at"] = at,
            ["status"] = status,
            ["due_at"] = dueAt,
            // A create establishes an explicit schedule baseline even when it clears both
            // values. Android must retain these source versions so a following PC time event is
            // not judged against the phone's receipt clock.
            ["due_updated_at"] = at,
            ["remind_at"] = remindAt,
            ["remind_updated_at"] = at,
            ["priority"] = priority,
            ["owner"] = "",
            ["assigner"] = draft.Assigner ?? "",
            ["next_action"] = draft.NextAction ?? "",
            ["next_steps"] = "[]",
            ["needs_report"] = draft.NeedsReport ?? 0,
            ["result"] = draft.Result ?? "",
            ["closed_at"] = string.Equals(status, "已闭环", StringComparison.Ordinal) ? at : "",
            ["closed_by"] = string.Equals(status, "已闭环", StringComparison.Ordinal) ? "pc" : "",
            ["category"] = itemType == "issue" && string.IsNullOrWhiteSpace(draft.Category)
                ? "安全"
                : draft.Category ?? "",
            ["severity"] = itemType == "issue" && string.IsNullOrWhiteSpace(draft.Severity)
                ? "一般"
                : draft.Severity ?? "",
            ["rectify_photos"] = NormalizeJsonArray(draft.RectifyPhotos, "rectify_photos"),
            ["biz_type"] = draft.BizType ?? "",
            ["source_kind"] = draft.SourceKind ?? "",
            ["planned_date"] = draft.PlannedDate ?? "",
            ["archived"] = 0,
            ["promoted_to"] = "",
            ["promoted_from"] = "",
            ["pending_decision"] = 0,
            ["origin_ref"] = draft.OriginRef ?? "",
            ["sync_rev"] = 1,
            ["canonical_type"] = canonicalType,
            ["canonical_status"] = canonicalStatus,
            ["business_date"] = string.IsNullOrWhiteSpace(draft.BusinessDate) ? at[..10] : draft.BusinessDate,
            ["created_at_ms"] = EpochMillis(at),
            ["updated_at_ms"] = EpochMillis(at),
            ["status_updated_at_ms"] = EpochMillis(at),
            ["due_updated_at_ms"] = EpochMillis(at),
            ["remind_updated_at_ms"] = EpochMillis(at),
            ["closed_at_ms"] = CanonicalItemContract.IsTerminal(canonicalStatus) ? EpochMillis(at) : 0L,
            // CR-100：待补全豁免是事后由用户按出来的，新建时恒为 0。
            ["completion_ignored"] = 0,
        };
        ValidateValues(values);
        return values;
    }

    private static Dictionary<string, object> ToValues(SiteItem item) => ItemSurface.ToValues(item);

    private static void ValidatePatchField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
        {
            throw new ArgumentException("PATCH 字段名不能为空。", nameof(field));
        }

        if (DerivedTimestampFields.Contains(field))
        {
            throw new ArgumentException($"字段 '{field}' 为派生戳，只能由写路径自动维护。", nameof(field));
        }

        if (!PatchableFields.Contains(field))
        {
            throw new ArgumentException($"字段 '{field}' 不允许写入。", nameof(field));
        }
    }

    private static object ConvertPatchValue(string field, object? rawValue) =>
        string.Equals(field, "needs_report", StringComparison.Ordinal)
            ? ConvertBinary(rawValue, field)
            : string.Equals(field, "next_steps", StringComparison.Ordinal)
                ? NormalizeNextSteps(ToText(rawValue))
                : ToText(rawValue);

    private static void EnsureTypeSpecificPatchFields(
        IReadOnlyDictionary<string, object> values,
        IReadOnlyList<FieldChange> changes)
    {
        var itemType = GetString(values, "item_type");
        foreach (var change in changes)
        {
            if (change.IsAutomatic || change.IsTextAppend)
            {
                continue;
            }

            if (change.Field is "category" or "severity" or "rectify_photos")
            {
                if (!string.Equals(itemType, "issue", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"字段 '{change.Field}' 仅适用于 issue。", nameof(changes));
                }
            }

            if (change.Field is "biz_type" or "source_kind" or "planned_date")
            {
                if (!string.Equals(itemType, "task", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"字段 '{change.Field}' 仅适用于 task。", nameof(changes));
                }
            }
        }
    }

    private static void ValidateValues(IReadOnlyDictionary<string, object> values)
    {
        var itemType = GetString(values, "item_type");
        if (!ItemTypes.Contains(itemType))
        {
            throw new ArgumentException("item_type 必须为 issue、task 或 note。");
        }

        ValidateJsonArray(GetString(values, "photos"), "photos");
        ValidateJsonArray(GetString(values, "tags"), "tags");
        ValidateJsonArray(GetString(values, "rectify_photos"), "rectify_photos");
        if (string.IsNullOrWhiteSpace(GetString(values, "text"))
            && !HasJsonArrayEntries(GetString(values, "photos"))
            && !HasJsonArrayEntries(GetString(values, "rectify_photos")))
        {
            throw new ArgumentException("text 为空时至少需要一张照片。", nameof(values));
        }
        var nextSteps = ParseNextSteps(GetString(values, "next_steps"));
        var needsReport = GetInt32(values, "needs_report");
        if (needsReport is not 0 and not 1)
        {
            throw new ArgumentException("needs_report 只能为 0 或 1。");
        }

        if (string.Equals(itemType, "note", StringComparison.Ordinal) && nextSteps.Count != 0)
        {
            throw new ArgumentException("note 不允许填写 next_steps。", nameof(values));
        }

        if (string.Equals(itemType, "note", StringComparison.Ordinal))
        {
            foreach (var field in new[]
                     {
                         "status", "due_at", "remind_at", "planned_date", "priority", "owner", "result",
                     })
            {
                if (!string.IsNullOrWhiteSpace(GetString(values, field)))
                {
                    throw new ArgumentException($"note 不允许填写 {field}。", nameof(values));
                }
            }

            if (GetInt32(values, "pending_decision") != 0)
            {
                throw new ArgumentException("note 不允许填写 pending_decision。", nameof(values));
            }

            return;
        }

        var status = GetString(values, "status");
        if (!Statuses.Contains(status))
        {
            throw new ArgumentException("issue/task 的 status 必须为 未处理、跟进中 或 已闭环。", nameof(values));
        }

        var priority = GetString(values, "priority");
        if (!Priorities.Contains(priority))
        {
            throw new ArgumentException("priority 必须为 督办、跟进 或 记录。", nameof(values));
        }

        if (string.Equals(status, "已闭环", StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(GetString(values, "result")))
        {
            throw new ArgumentException("闭环必须写结果");
        }

        if (string.Equals(itemType, "issue", StringComparison.Ordinal))
        {
            var category = GetString(values, "category");
            if (string.IsNullOrWhiteSpace(category))
            {
                throw new ArgumentException("issue.category 必填。", nameof(values));
            }

            if (!IssueCategories.Contains(category))
            {
                throw new ArgumentException("category 不在允许的 issue 分类中。", nameof(values));
            }

            var severity = GetString(values, "severity");
            if (!Severities.Contains(severity))
            {
                throw new ArgumentException("severity 必须为 一般、较大 或 重大。", nameof(values));
            }
        }
    }

    private static int CountIncompleteSteps(IReadOnlyDictionary<string, object> values) =>
        ParseNextSteps(GetString(values, "next_steps")).Count(step => step.Done == 0);

    private static bool ShouldEmitCreate(IReadOnlyDictionary<string, object> values) =>
        GetInt32(values, "archived") == 0
        && string.IsNullOrWhiteSpace(GetString(values, "origin_ref"));

    private static bool IsClosureItem(IReadOnlyDictionary<string, object> values) =>
        CanonicalItemContract.IsClosureType(GetString(values, "canonical_type"));

    private static string EffectiveCanonicalType(SiteItem item) =>
        string.IsNullOrWhiteSpace(item.CanonicalType)
            ? CanonicalItemContract.TypeForLegacyRow(item.ItemType)
            : CanonicalItemContract.NormalizeType(item.CanonicalType);

    private static string EffectiveCanonicalStatus(SiteItem item) =>
        string.IsNullOrWhiteSpace(item.CanonicalStatus)
            ? CanonicalItemContract.StatusForLegacyRow(item.Status, EffectiveCanonicalType(item))
            : CanonicalItemContract.NormalizeStatus(item.CanonicalStatus);

    private static string GetDownlinkTargetId(IReadOnlyDictionary<string, object> values)
    {
        var originRef = GetString(values, "origin_ref");
        return string.IsNullOrWhiteSpace(originRef) ? GetString(values, "id") : originRef;
    }

    private static string GetDownlinkTargetId(SiteItem item) =>
        string.IsNullOrWhiteSpace(item.OriginRef) ? item.Id : item.OriginRef;

    private static async Task<bool> HasPhoneCounterpartAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, object> values,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(GetString(values, "origin_ref"))
            || string.Equals(GetString(values, "created_by"), "sj", StringComparison.Ordinal)
            || !string.IsNullOrWhiteSpace(GetString(values, "promoted_from")))
        {
            return true;
        }

        if (await MobileCounterpartStore.ExistsAsync(
                connection,
                transaction,
                GetString(values, "id"),
                cancellationToken))
        {
            return true;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
              SELECT 1 FROM sync_outbox
              WHERE item_id=$itemId AND event IN ('create', 'promote'))
            """;
        command.Parameters.AddWithValue("$itemId", GetString(values, "id"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task DeleteReminderFiredAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM reminder_fired WHERE item_id=$itemId";
        command.Parameters.AddWithValue("$itemId", itemId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, object> values,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO items({string.Join(", ", ItemColumns)}) " +
                              $"VALUES({string.Join(", ", ItemColumns.Select(column => "$" + column))})";
        foreach (var column in ItemColumns)
        {
            command.Parameters.AddWithValue("$" + column, values[column]);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        IReadOnlyDictionary<string, object> values,
        IEnumerable<string> fields,
        CancellationToken cancellationToken)
    {
        var orderedFields = ItemColumns
            .Where(column => !string.Equals(column, "id", StringComparison.Ordinal) && fields.Contains(column, StringComparer.Ordinal))
            .ToArray();
        if (orderedFields.Length == 0)
        {
            throw new InvalidOperationException("未指定可写入的 items 字段。");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE items SET {string.Join(", ", orderedFields.Select(field => field + "=$" + field))} " +
                              "WHERE id=$id";
        foreach (var field in orderedFields)
        {
            command.Parameters.AddWithValue("$" + field, values[field]);
        }

        command.Parameters.AddWithValue("$id", itemId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new KeyNotFoundException($"未找到事项 '{itemId}'。");
        }
    }

    /// <summary>CR-031：完整创建批——$entity/set + 全部冻结复制字段。</summary>
    private static void RecordItemCreate(
        ReplicationCollector collector,
        IReadOnlyDictionary<string, object> values,
        string at)
    {
        var itemId = GetString(values, "id");
        collector.AddRegister(
            "items",
            itemId,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);
        foreach (var field in ItemSurface.ReplicatedFields)
        {
            collector.AddRegister(
                "items",
                itemId,
                field,
                "set",
                ReplicationSurface.ValueElement("items", field, values[field]),
                at);
        }
    }

    private static async Task<TimelineEntry> InsertTimelineAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        string itemId,
        string at,
        string action,
        string content,
        CancellationToken cancellationToken)
    {
        // CR-031：先预分配 append 的 op_id，同一个值写进 timeline.event_id。
        var eventId = collector.AddTimelineAppend(itemId, at, "pc", action, content, at);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO timeline(item_id, at, by_end, action, content, event_id)
            VALUES($itemId, $at, 'pc', $action, $content, $eventId)
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$eventId", eventId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var idCommand = connection.CreateCommand();
        idCommand.Transaction = transaction;
        idCommand.CommandText = "SELECT last_insert_rowid()";
        var id = Convert.ToInt64(
            await idCommand.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        return new TimelineEntry
        {
            Id = id,
            ItemId = itemId,
            At = at,
            ByEnd = "pc",
            Action = action,
            Content = content,
            EventId = eventId,
        };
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
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win', $table, $itemId, $field, $operation, $oldValue, $newValue, 'success', $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertOutboxAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string eventName,
        string itemId,
        string payload,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO sync_outbox(at, event, item_id, payload, delivered)
            VALUES($at, $event, $itemId, $payload, 0)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$event", eventName);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$payload", payload);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<SiteItem> ReadItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ItemSelect + " WHERE id=$id";
        command.Parameters.AddWithValue("$id", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new KeyNotFoundException($"未找到事项 '{itemId}'。");
        }

        return ReadSiteItem(reader);
    }

    private static SiteItem ReadSiteItem(SqliteDataReader reader) => ItemSurface.ReadSiteItem(reader);

    private static (string Action, string Content) DescribeTimelineChange(FieldChange change, bool pendingDecisionCleared)
    {
        if (change.IsTextAppend)
        {
            return ("append_text", change.NewValue);
        }

        return change.Field switch
        {
            "rectify_photos" => ("append_photo", "更新整改照片"),
            "status" => ("status", pendingDecisionCleared
                ? $"状态：{change.NewValue}；已清除待决策标记"
                : $"状态：{change.NewValue}"),
            "due_at" => ("due", $"到期时间：{change.NewValue}"),
            "remind_at" => ("due", $"提醒时间：{change.NewValue}"),
            "linked_node" => ("link", $"关联节点：{change.NewValue}"),
            _ => ("note", $"更新 {change.Field}：{change.NewValue}"),
        };
    }

    private static void EnsureMutable(SiteItem item)
    {
        if (string.Equals(item.ItemType, "note", StringComparison.Ordinal)
            && (!string.IsNullOrWhiteSpace(item.PromotedTo) || item.Archived != 0))
        {
            throw new InvalidOperationException("已升格或归档的随手记只读。");
        }
    }

    private static string NormalizeJsonArray(string? value, string field)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "[]" : value;
        ValidateJsonArray(normalized, field);
        return normalized;
    }

    private static void ValidateJsonArray(string value, string field)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"{field} 必须为 JSON 数组。");
            }
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"{field} 必须为 JSON 数组。", exception);
        }
    }

    /// <summary>
    /// Create/Promote 写入边界：photos/rectify_photos 的每个元素必须是非空字符串，并且落在
    /// 共同 canonical 远端命名空间（{businessDate}/原图/{recordId}/{fileName}）。Create 拥有
    /// 目标记录 ID，因此路径目录必须属于该记录；Promotion 保留源记录的已完成引用，因此按
    /// 共享引用规则校验（记录目录任意）。与 Android codec 的
    /// canonicalPhotoRemotePathOrNull/canonicalPhotoRemoteReferenceOrNull 逐字对称，禁止
    /// 非字符串、null、遍历、错误 recordId 与不规范路径进入 outbox。
    /// </summary>
    private static void ValidateCanonicalPhotoElements(
        IReadOnlyDictionary<string, object> values,
        string field,
        bool requireOwnRecordId)
    {
        var businessDate = GetString(values, "business_date");
        // The wire identity Android validates against is the event item_id: the local id for
        // PC-originated creates, or the origin_ref for mobile-linked records.  A mobile-linked
        // record never emits a create event, so using the downlink target id here is exactly
        // as strict for wire-relevant payloads while accepting the record's own references.
        var recordId = requireOwnRecordId ? GetDownlinkTargetId(values) : null;
        using var document = JsonDocument.Parse(GetString(values, field));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"{field} 必须为 JSON 数组。");
        }

        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
            {
                throw new ArgumentException($"{field} 的每个元素必须是非空字符串。");
            }

            if (NormalizeCanonicalPhotoPath(element.GetString()!, businessDate, recordId) is null)
            {
                throw new ArgumentException(
                    $"{field} 含不合法的共同照片路径：{element.GetString()}（应为 {businessDate}/原图/{(recordId ?? "<记录ID>")}/<文件>）。");
            }
        }
    }

    /// <summary>Strictly mirrors the Android StorageContract canonical photo reference rules.</summary>
    private static string? NormalizeCanonicalPhotoPath(string raw, string businessDate, string? recordId)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(businessDate))
        {
            return null;
        }

        var normalized = raw.Trim().Replace('\\', '/');
        const string cloudRootPrefix = "/工地记录/";
        string relative;
        if (normalized.StartsWith(cloudRootPrefix, StringComparison.Ordinal))
        {
            relative = normalized[cloudRootPrefix.Length..];
        }
        else if (normalized.StartsWith("/", StringComparison.Ordinal))
        {
            return null;
        }
        else if (normalized.StartsWith("原图/", StringComparison.Ordinal))
        {
            relative = $"{businessDate}/{normalized}";
        }
        else if (normalized.StartsWith("original/", StringComparison.Ordinal))
        {
            relative = $"{businessDate}/原图/{normalized["original/".Length..]}";
        }
        else
        {
            relative = normalized;
        }

        var canonical = relative.StartsWith($"{businessDate}/original/", StringComparison.Ordinal)
            ? $"{businessDate}/原图/{relative[($"{businessDate}/original/").Length..]}"
            : relative;
        var segments = canonical.Split('/');
        if (segments.Length != 4
            || !string.Equals(segments[0], businessDate, StringComparison.Ordinal)
            || !string.Equals(segments[1], "原图", StringComparison.Ordinal)
            || canonical.EndsWith("/", StringComparison.Ordinal)
            || canonical.Contains("://", StringComparison.Ordinal)
            || segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
        {
            return null;
        }

        if (recordId is not null && !string.Equals(segments[2], recordId, StringComparison.Ordinal))
        {
            return null;
        }

        return canonical;
    }

    private static bool HasJsonArrayEntries(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.GetArrayLength() > 0;
    }

    private static string NormalizeNextSteps(string value) => SerializeNextSteps(ParseNextSteps(value));

    private static List<ChecklistStep> ParseNextSteps(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("next_steps 必须为 JSON 数组。");
            }

            var steps = new List<ChecklistStep>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("next_steps 的每条必须是对象。");
                }

                if (!element.TryGetProperty("text", out var textElement)
                    || textElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(textElement.GetString()))
                {
                    throw new ArgumentException("next_steps 的每条 text 不能为空。");
                }

                if (!element.TryGetProperty("done", out var doneElement)
                    || doneElement.ValueKind != JsonValueKind.Number
                    || !doneElement.TryGetInt32(out var done)
                    || done is not 0 and not 1)
                {
                    throw new ArgumentException("next_steps 的每条 done 只能为 0 或 1。");
                }

                if (!element.TryGetProperty("done_at", out var doneAtElement)
                    || doneAtElement.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException("next_steps 的每条必须包含 done_at。");
                }

                var doneAt = doneAtElement.GetString() ?? "";
                if (done == 1 && string.IsNullOrEmpty(doneAt))
                {
                    throw new ArgumentException("已完成的下一步必须填写 done_at。");
                }

                if (!string.IsNullOrEmpty(doneAt)
                    && !DateTimeOffset.TryParse(
                        doneAt,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out _))
                {
                    throw new ArgumentException("next_steps.done_at 必须为 ISO8601 时间或空串。");
                }

                steps.Add(new ChecklistStep(textElement.GetString()!, done, doneAt));
            }

            return steps;
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("next_steps 必须为 JSON 数组。", exception);
        }
    }

    private static string SerializeNextSteps(IEnumerable<ChecklistStep> steps) =>
        JsonSerializer.Serialize(steps.Select(step => new
        {
            text = step.Text,
            done = step.Done,
            done_at = step.DoneAt,
        }));

    private static int ConvertBinary(object? rawValue, string field)
    {
        var text = ToText(rawValue);
        if (text == "0")
        {
            return 0;
        }

        if (text == "1")
        {
            return 1;
        }

        throw new ArgumentException($"{field} 只能为 0 或 1。");
    }

    private static string ToText(object? value) => value switch
    {
        null => "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.Null } => "",
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        JsonElement element => element.GetRawText(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static string GetString(IReadOnlyDictionary<string, object> values, string field) =>
        ToText(values[field]);

    private static int GetInt32(IReadOnlyDictionary<string, object> values, string field) =>
        Convert.ToInt32(values[field], CultureInfo.InvariantCulture);

    private static long GetInt64(IReadOnlyDictionary<string, object> values, string field) =>
        Convert.ToInt64(values[field], CultureInfo.InvariantCulture);

    private static bool ValuesEqual(object oldValue, object newValue) =>
        string.Equals(ToAuditValue(oldValue), ToAuditValue(newValue), StringComparison.Ordinal);

    private static string ToAuditValue(object? value) => ToText(value);

    private static string CreateAuditSummary(IReadOnlyDictionary<string, object> values) =>
        JsonSerializer.Serialize(new
        {
            item_type = GetString(values, "item_type"),
            text = GetString(values, "text"),
            due_at = GetString(values, "due_at"),
            remind_at = GetString(values, "remind_at"),
        });

    private static string Now() => SiteClock.Now();

    private static long EpochMillis(string timestamp) => DateTimeOffset.Parse(
        timestamp,
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds();

    private static string FormatEpochMillis(long timestamp) => DateTimeOffset
        .FromUnixTimeMilliseconds(timestamp)
        .ToOffset(SiteClock.ChinaOffset)
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// Status events need a stable ordering even when multiple local transitions occur in one
    /// clock millisecond.  The independent version is therefore monotonic per record; it is not
    /// reused for body/management edits.
    /// </summary>
    private static long NextStatusVersion(long current, string timestamp) =>
        Math.Max(EpochMillis(timestamp), current + 1);

    /// <summary>
    /// Due and preparation-reminder fields each own an LWW clock.  A fast pair of local edits
    /// (or a wall-clock rollback) therefore cannot produce an equal version and be deferred as
    /// an ambiguous cross-device conflict.
    /// </summary>
    private static long NextTimeVersion(long current, string timestamp) =>
        Math.Max(EpochMillis(timestamp), current + 1);

    private static long? EpochMillisOrNull(string timestamp) => string.IsNullOrWhiteSpace(timestamp)
        ? null
        : EpochMillis(timestamp);

    private static string NewPcId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> suffix = stackalloc char[5];
        for (var index = 0; index < suffix.Length; index++)
        {
            suffix[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return $"pc-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{new string(suffix)}";
    }

    private sealed record FieldChange(
        string Field,
        string OldValue,
        string NewValue,
        bool IsTextAppend = false,
        bool IsAutomatic = false);

    private sealed record ChecklistStep(string Text, int Done, string DoneAt);
}
