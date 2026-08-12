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
    private static readonly string[] ItemColumns =
    {
        "id", "item_type", "text", "photos", "created_at", "created_by", "site_area",
        "linked_node", "tags", "updated_at", "status", "due_at", "due_updated_at",
        "remind_at", "remind_updated_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity",
        "rectify_photos", "biz_type", "source_kind", "planned_date", "archived", "promoted_to",
        "promoted_from", "pending_decision", "origin_ref", "sync_rev",
    };

    /// <summary>CR-031：设计 31 §5.1 的 items 冻结复制面（不含派生/本地字段）。</summary>
    private static readonly string[] ReplicatedItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static readonly HashSet<string> ReplicatedItemFieldSet =
        new(ReplicatedItemFields, StringComparer.Ordinal);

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

    private static readonly HashSet<string> PatchableFields = new(StringComparer.Ordinal)
    {
        // 04 §四通用层
        "text", "site_area", "linked_node", "tags", "item_type",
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

    private const string ItemSelect = "SELECT " +
        "id, item_type, text, photos, created_at, created_by, site_area, linked_node, tags, updated_at, " +
        "status, due_at, due_updated_at, remind_at, remind_updated_at, priority, owner, assigner, " +
        "next_action, next_steps, needs_report, result, closed_at, closed_by, category, severity, rectify_photos, " +
        "biz_type, source_kind, planned_date, archived, promoted_to, promoted_from, pending_decision, " +
        "origin_ref, sync_rev FROM items";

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
                    due_at = GetString(values, "due_at"),
                    remind_at = GetString(values, "remind_at"),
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
                    result = GetString(values, "result"),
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

            if (string.Equals(existing.ItemType, "note", StringComparison.Ordinal)
                && !string.Equals(GetString(values, "item_type"), "note", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("随手记升格必须调用 PromoteAsync。");
            }

            EnsureTypeSpecificPatchFields(values, changes);
            NormalizeAfterTypeChange(existing.ItemType, values, changes, fieldsToPersist);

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
                if (string.IsNullOrWhiteSpace(GetString(values, "result")))
                {
                    throw new ArgumentException("闭环必须写结果");
                }

                var incompleteSteps = CountIncompleteSteps(values);
                if (incompleteSteps > 0)
                {
                    throw new InvalidOperationException($"还有 {incompleteSteps} 条下一步未完成");
                }

                values["closed_at"] = at;
                values["closed_by"] = "pc";
                fieldsToPersist.Add("closed_at");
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
                fieldsToPersist.Add("due_updated_at");
            }

            var remindChanged = changes.Any(change => string.Equals(change.Field, "remind_at", StringComparison.Ordinal));
            if (remindChanged)
            {
                values["remind_updated_at"] = at;
                fieldsToPersist.Add("remind_updated_at");
            }

            ValidateValues(values);

            values["updated_at"] = at;
            values["sync_rev"] = existing.SyncRev + 1;
            fieldsToPersist.Add("updated_at");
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
                        due_at = GetString(values, "due_at"),
                        due_updated_at = GetString(values, "due_updated_at"),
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
                        remind_at = GetString(values, "remind_at"),
                        remind_updated_at = GetString(values, "remind_updated_at"),
                    }),
                    token);
            }

            if (closing && await HasPhoneCounterpartAsync(connection, transaction, values, token))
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
                        result = GetString(values, "result"),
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

        if (mode == CloseMode.Normal)
        {
            return PatchAsync(
                itemId,
                new ItemPatch(new Dictionary<string, object?>
                {
                    ["status"] = "已闭环",
                    ["result"] = result,
                }),
                cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(result))
        {
            throw new ArgumentException("闭环必须写结果");
        }

        return ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemAsync(connection, transaction, itemId, token);
            EnsureMutable(existing);
            if (existing.ItemType is not "issue" and not "task")
            {
                throw new InvalidOperationException("只有 issue/task 可以闭环。");
            }

            if (string.Equals(existing.Status, "已闭环", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("事项已闭环。");
            }

            var at = Now();
            var incompleteSteps = CountIncompleteSteps(ToValues(existing));
            var values = ToValues(existing);
            values["status"] = "已闭环";
            values["result"] = result;
            values["closed_at"] = at;
            values["closed_by"] = "pc";
            values["updated_at"] = at;
            values["sync_rev"] = existing.SyncRev + 1;
            var pendingDecisionCleared = existing.PendingDecision != 0;
            if (pendingDecisionCleared)
            {
                values["pending_decision"] = 0;
            }

            ValidateValues(values);
            var fields = new List<string>
            {
                "status", "result", "closed_at", "closed_by", "updated_at", "sync_rev",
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
                result,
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
                $"终止闭环（含 {incompleteSteps} 条未完成下一步）",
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
                        result = GetString(values, "result"),
                    }),
                    token);
            }

            return await ReadItemAsync(connection, transaction, itemId, token);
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
            }, at);
            taskValues["promoted_from"] = source.Id;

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
                    text = source.Text,
                    due_at = GetString(taskValues, "due_at"),
                }),
                token);

            if (!string.IsNullOrWhiteSpace(GetString(taskValues, "remind_at")))
            {
                await InsertOutboxAsync(
                    connection,
                    transaction,
                    at,
                    "remind",
                    GetString(taskValues, "id"),
                    JsonSerializer.Serialize(new
                    {
                        remind_at = GetString(taskValues, "remind_at"),
                        remind_updated_at = GetString(taskValues, "remind_updated_at"),
                    }),
                    token);
            }

            return new PromotionResult(
                await ReadItemAsync(connection, transaction, noteId, token),
                await ReadItemAsync(connection, transaction, GetString(taskValues, "id"), token));
        }, cancellationToken);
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

    private static Dictionary<string, object> CreateValues(ItemDraft draft, string at)
    {
        var itemType = draft.ItemType ?? "";
        if (!ItemTypes.Contains(itemType))
        {
            throw new ArgumentException("item_type 必须为 issue、task 或 note。", nameof(draft));
        }

        var isClosureItem = itemType is "issue" or "task";
        var status = isClosureItem && string.IsNullOrWhiteSpace(draft.Status)
            ? "未处理"
            : draft.Status ?? "";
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
            ["due_updated_at"] = string.IsNullOrWhiteSpace(dueAt) ? "" : at,
            ["remind_at"] = remindAt,
            ["remind_updated_at"] = string.IsNullOrWhiteSpace(remindAt) ? "" : at,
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
        };
        ValidateValues(values);
        return values;
    }

    private static Dictionary<string, object> ToValues(SiteItem item) => new(StringComparer.Ordinal)
    {
        ["id"] = item.Id,
        ["item_type"] = item.ItemType,
        ["text"] = item.Text,
        ["photos"] = item.Photos,
        ["created_at"] = item.CreatedAt,
        ["created_by"] = item.CreatedBy,
        ["site_area"] = item.SiteArea,
        ["linked_node"] = item.LinkedNode,
        ["tags"] = item.Tags,
        ["updated_at"] = item.UpdatedAt,
        ["status"] = item.Status,
        ["due_at"] = item.DueAt,
        ["due_updated_at"] = item.DueUpdatedAt,
        ["remind_at"] = item.RemindAt,
        ["remind_updated_at"] = item.RemindUpdatedAt,
        ["priority"] = item.Priority,
        ["owner"] = item.Owner,
        ["assigner"] = item.Assigner,
        ["next_action"] = item.NextAction,
        ["next_steps"] = item.NextSteps,
        ["needs_report"] = item.NeedsReport,
        ["result"] = item.Result,
        ["closed_at"] = item.ClosedAt,
        ["closed_by"] = item.ClosedBy,
        ["category"] = item.Category,
        ["severity"] = item.Severity,
        ["rectify_photos"] = item.RectifyPhotos,
        ["biz_type"] = item.BizType,
        ["source_kind"] = item.SourceKind,
        ["planned_date"] = item.PlannedDate,
        ["archived"] = item.Archived,
        ["promoted_to"] = item.PromotedTo,
        ["promoted_from"] = item.PromotedFrom,
        ["pending_decision"] = item.PendingDecision,
        ["origin_ref"] = item.OriginRef,
        ["sync_rev"] = item.SyncRev,
    };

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

    private static void NormalizeAfterTypeChange(
        string oldItemType,
        Dictionary<string, object> values,
        List<FieldChange> changes,
        ISet<string> fieldsToPersist)
    {
        var newItemType = GetString(values, "item_type");
        if (string.Equals(oldItemType, newItemType, StringComparison.Ordinal))
        {
            return;
        }

        if (newItemType is "issue" or "task")
        {
            AddAutomaticValueIfChanged(values, changes, fieldsToPersist, "status", "未处理");
            AddAutomaticValueIfChanged(values, changes, fieldsToPersist, "priority", "跟进");
        }

        if (string.Equals(newItemType, "issue", StringComparison.Ordinal))
        {
            AddAutomaticValueIfChanged(values, changes, fieldsToPersist, "category", "安全");
            AddAutomaticValueIfChanged(values, changes, fieldsToPersist, "severity", "一般");
        }
    }

    private static void AddAutomaticValueIfChanged(
        Dictionary<string, object> values,
        List<FieldChange> changes,
        ISet<string> fieldsToPersist,
        string field,
        string defaultValue)
    {
        if (!string.IsNullOrWhiteSpace(GetString(values, field)))
        {
            return;
        }

        var oldValue = ToAuditValue(values[field]);
        values[field] = defaultValue;
        fieldsToPersist.Add(field);
        changes.Add(new FieldChange(field, oldValue, defaultValue, IsAutomatic: true));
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
        IsClosureItem(values)
        && string.IsNullOrWhiteSpace(GetString(values, "origin_ref"));

    private static bool IsClosureItem(IReadOnlyDictionary<string, object> values) =>
        GetString(values, "item_type") is "issue" or "task";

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
        foreach (var field in ReplicatedItemFields)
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

    private static SiteItem ReadSiteItem(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        ItemType = GetString(reader, 1),
        Text = GetString(reader, 2),
        Photos = GetString(reader, 3),
        CreatedAt = GetString(reader, 4),
        CreatedBy = GetString(reader, 5),
        SiteArea = GetString(reader, 6),
        LinkedNode = GetString(reader, 7),
        Tags = GetString(reader, 8),
        UpdatedAt = GetString(reader, 9),
        Status = GetString(reader, 10),
        DueAt = GetString(reader, 11),
        DueUpdatedAt = GetString(reader, 12),
        RemindAt = GetString(reader, 13),
        RemindUpdatedAt = GetString(reader, 14),
        Priority = GetString(reader, 15),
        Owner = GetString(reader, 16),
        Assigner = GetString(reader, 17),
        NextAction = GetString(reader, 18),
        NextSteps = GetString(reader, 19),
        NeedsReport = GetInt32(reader, 20),
        Result = GetString(reader, 21),
        ClosedAt = GetString(reader, 22),
        ClosedBy = GetString(reader, 23),
        Category = GetString(reader, 24),
        Severity = GetString(reader, 25),
        RectifyPhotos = GetString(reader, 26),
        BizType = GetString(reader, 27),
        SourceKind = GetString(reader, 28),
        PlannedDate = GetString(reader, 29),
        Archived = GetInt32(reader, 30),
        PromotedTo = GetString(reader, 31),
        PromotedFrom = GetString(reader, 32),
        PendingDecision = GetInt32(reader, 33),
        OriginRef = GetString(reader, 34),
        SyncRev = GetInt32(reader, 35),
    };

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

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private static int GetInt32(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetInt64(ordinal), CultureInfo.InvariantCulture);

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

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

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
