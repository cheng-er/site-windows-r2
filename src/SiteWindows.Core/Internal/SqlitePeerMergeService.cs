using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// M4 C2C merge writer. One peer snapshot is applied under the process-wide write gate and one
/// IMMEDIATE transaction; endpoint bookkeeping is committed only after every content table.
/// </summary>
internal sealed class SqlitePeerMergeService(
    SqliteConnectionFactory connections,
    bool relayPhoneChanges) : IPeerMergeService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] ItemColumns =
    {
        "id", "item_type", "text", "photos", "created_at", "created_by", "site_area",
        "linked_node", "tags", "updated_at", "status", "due_at", "due_updated_at",
        "remind_at", "remind_updated_at", "priority", "owner", "assigner", "next_action",
        "next_steps", "needs_report", "result", "closed_at", "closed_by", "category",
        "severity", "rectify_photos", "biz_type", "source_kind", "planned_date", "archived",
        "promoted_to", "promoted_from", "pending_decision", "origin_ref", "sync_rev",
    };

    private static readonly string[] ProgressColumns =
    {
        "id", "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary",
        "is_leaf", "status", "planned_start", "target_finish", "latest_progress",
        "actual_finish_date", "updated_at", "delay_reason", "impact_assessment",
        "recovery_action", "delay_note", "needs_report", "gantt", "source", "locked",
        "locked_at", "locked_by",
    };

    public async Task<PeerMergeResult> MergePeerStateAsync(
        string peerJson,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        var state = ParseState(peerJson);
        ValidateState(state);
        var at = now.ToString("O", CultureInfo.InvariantCulture);

        await SqliteWriteGate.Instance.WaitAsync(ct);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(ct);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var previousCursor = await ReadCursorAsync(connection, transaction, state.DeviceId, ct);
                if (state.SyncRevWatermark <= previousCursor)
                {
                    transaction.Commit();
                    return new PeerMergeResult
                    {
                        PeerId = state.DeviceId,
                        MergedAt = now,
                        PreviousCursor = previousCursor,
                        Cursor = previousCursor,
                        Skipped = true,
                    };
                }

                // CR-031：v1 真正应用的业务变化在本事务内生成本机 shadow operation。
                var collector = new ReplicationCollector();
                _ = SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction, collector);
                var counts = new MergeCounts();
                await MergeTombstonesAsync(connection, transaction, collector, state.Tombstones, at, counts, ct);
                await MergeItemsAsync(connection, transaction, collector, state.Items, at, counts, ct);
                await MergeRecurrencesAsync(connection, transaction, collector, state.Recurrences, at, counts, ct);
                await MergeProgressNodesAsync(connection, transaction, collector, state.ProgressNodes, at, counts, ct);
                await MergeDailyLogsAsync(connection, transaction, collector, state.DailyLogs, at, counts, ct);
                await MergeTimelineAsync(connection, transaction, collector, state.Timeline, at, counts, ct);
                await WriteCursorAsync(
                    connection,
                    transaction,
                    state.DeviceId,
                    state.SyncRevWatermark,
                    ct);
                await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, ct);

                transaction.Commit();
                return new PeerMergeResult
                {
                    PeerId = state.DeviceId,
                    MergedAt = now,
                    PreviousCursor = previousCursor,
                    Cursor = state.SyncRevWatermark,
                    AddedCount = counts.Added,
                    UpdatedCount = counts.Updated,
                    DeletedCount = counts.Deleted,
                    TimelineAddedCount = counts.TimelineAdded,
                    ConflictCount = counts.Conflicts,
                    RelayedEventCount = counts.Relayed,
                };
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

    private async Task MergeItemsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<SiteItem> incomingItems,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        foreach (var incoming in incomingItems)
        {
            var tombstone = await ReadTombstoneAsync(connection, transaction, incoming.Id, "items", ct);
            if (tombstone is not null && CompareMoments(tombstone.DeletedAt, incoming.UpdatedAt) >= 0)
            {
                continue;
            }

            var restoringEntity = tombstone is not null;
            if (restoringEntity)
            {
                await DeleteTombstoneAsync(connection, transaction, incoming.Id, "items", at, ct);
            }

            var local = await ReadItemAsync(connection, transaction, incoming.Id, ct);
            if (local is null)
            {
                await InsertItemAsync(connection, transaction, incoming, ct);
                RecordPeerItemCreate(collector, incoming, at);
                await InsertAuditAsync(
                    connection, transaction, at, "items", incoming.Id, "", "create", "",
                    JsonSerializer.Serialize(incoming), ct);
                counts.Added++;
                if (relayPhoneChanges)
                {
                    counts.Relayed += await RelayNewItemAsync(connection, transaction, incoming, at, ct);
                }

                continue;
            }

            var peerWholeWins = PeerWins(
                incoming.UpdatedAt,
                JsonSerializer.Serialize(incoming),
                local.UpdatedAt,
                JsonSerializer.Serialize(local));
            var merged = peerWholeWins ? incoming : local;

            if (PeerWins(
                    incoming.DueUpdatedAt,
                    incoming.DueAt,
                    local.DueUpdatedAt,
                    local.DueAt))
            {
                merged = merged with
                {
                    DueAt = incoming.DueAt,
                    DueUpdatedAt = incoming.DueUpdatedAt,
                };
            }
            else
            {
                merged = merged with
                {
                    DueAt = local.DueAt,
                    DueUpdatedAt = local.DueUpdatedAt,
                };
            }

            if (PeerWins(
                    incoming.RemindUpdatedAt,
                    incoming.RemindAt,
                    local.RemindUpdatedAt,
                    local.RemindAt))
            {
                merged = merged with
                {
                    RemindAt = incoming.RemindAt,
                    RemindUpdatedAt = incoming.RemindUpdatedAt,
                };
            }
            else
            {
                merged = merged with
                {
                    RemindAt = local.RemindAt,
                    RemindUpdatedAt = local.RemindUpdatedAt,
                };
            }

            // Closure is a monotonic terminal state. Whichever side is already closed supplies
            // closure fields even when the other side has a later general updated_at value.
            if (IsClosed(local) && !IsClosed(incoming))
            {
                merged = merged with
                {
                    Status = "已闭环",
                    Result = local.Result,
                    ClosedAt = local.ClosedAt,
                    ClosedBy = local.ClosedBy,
                };
            }
            else if (!IsClosed(local) && IsClosed(incoming))
            {
                merged = merged with
                {
                    Status = "已闭环",
                    Result = incoming.Result,
                    ClosedAt = incoming.ClosedAt,
                    ClosedBy = incoming.ClosedBy,
                };
            }

            merged = merged with { SyncRev = Math.Max(local.SyncRev, incoming.SyncRev) };
            var changes = ItemChanges(local, merged);
            var rejectedChanges = ItemChanges(incoming, merged);
            if (restoringEntity)
            {
                RecordEntityActive(collector, "items", incoming.Id, at);
            }

            if (changes.Count == 0 && rejectedChanges.Count == 0 && !restoringEntity)
            {
                continue;
            }

            if (changes.Count > 0)
            {
                await UpdateItemAsync(connection, transaction, merged, ct);
                // CR-031：v1 实际应用的字段变化 → 本机 shadow set（只记冻结复制面）。
                foreach (var change in changes)
                {
                    if (!ReplicatedItemFieldSet.Contains(change.Field))
                    {
                        continue;
                    }

                    collector.AddRegister(
                        "items",
                        incoming.Id,
                        change.Field,
                        "set",
                        ReplicationSurface.ValueElement("items", change.Field, change.NewValue),
                        at);
                }

                foreach (var change in changes)
                {
                    await InsertAuditAsync(
                        connection, transaction, at, "items", incoming.Id, change.Field, "update",
                        change.OldValue, change.NewValue, ct);
                }

                counts.Updated++;
            }

            foreach (var rejected in rejectedChanges)
            {
                await InsertAuditAsync(
                    connection, transaction, at, "items", incoming.Id, rejected.Field, "conflict",
                    rejected.OldValue, rejected.NewValue, ct);
            }

            counts.Conflicts += changes.Count + rejectedChanges.Count;
            if (relayPhoneChanges && changes.Count > 0)
            {
                counts.Relayed += await RelayItemChangesAsync(
                    connection,
                    transaction,
                    local,
                    merged,
                    changes.Select(change => change.Field).ToHashSet(StringComparer.Ordinal),
                    at,
                    ct);
            }
        }
    }

    private static async Task MergeRecurrencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<Recurrence> incomingRows,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        foreach (var incoming in incomingRows)
        {
            // Endpoint v1.0 carries created_at as the recurrence's only content clock.
            var tombstone = await ReadTombstoneAsync(connection, transaction, incoming.Id, "recurrences", ct);
            if (tombstone is not null && CompareMoments(tombstone.DeletedAt, incoming.CreatedAt) >= 0)
            {
                continue;
            }

            var restoringEntity = tombstone is not null;
            if (restoringEntity)
            {
                await DeleteTombstoneAsync(connection, transaction, incoming.Id, "recurrences", at, ct);
            }

            var local = await ReadRecurrenceAsync(connection, transaction, incoming.Id, ct);
            if (local is null)
            {
                await UpsertRecurrenceAsync(connection, transaction, incoming, ct);
                RecordPeerRecurrenceCreate(collector, incoming, at);
                await InsertAuditAsync(connection, transaction, at, "recurrences", incoming.Id, "", "create", "", JsonSerializer.Serialize(incoming), ct);
                counts.Added++;
            }
            else if (PeerWins(incoming.CreatedAt, JsonSerializer.Serialize(incoming), local.CreatedAt, JsonSerializer.Serialize(local))
                     && incoming != local)
            {
                await UpsertRecurrenceAsync(connection, transaction, incoming, ct);
                if (restoringEntity)
                {
                    RecordEntityActive(collector, "recurrences", incoming.Id, at);
                }

                RecordPeerRecurrenceChanges(collector, local, incoming, at);
                await InsertAuditAsync(connection, transaction, at, "recurrences", incoming.Id, "*", "update", JsonSerializer.Serialize(local), JsonSerializer.Serialize(incoming), ct);
                counts.Updated++;
                counts.Conflicts++;
            }
            else if (restoringEntity)
            {
                RecordEntityActive(collector, "recurrences", incoming.Id, at);
            }
        }
    }

    private static async Task MergeProgressNodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<ProgressNode> incomingRows,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        // CR-034 6.3：current generation 只由 marker FV 决定，本事务内读一次；
        // v1 merge 创建新节点时归属当前代并给完整 create batch 提供 generation 锚；无 marker 维持 legacy。
        string? currentGeneration = null;
        if (incomingRows.Count > 0)
        {
            currentGeneration = await SqliteReplicationV2GenerationResolver.ReadCurrentGenerationAsync(
                connection, transaction, ct);
        }

        foreach (var incoming in incomingRows)
        {
            var tombstone = await ReadTombstoneAsync(connection, transaction, incoming.Id, "progress_nodes", ct);
            if (tombstone is not null && CompareMoments(tombstone.DeletedAt, incoming.UpdatedAt) >= 0)
            {
                continue;
            }

            var restoringEntity = tombstone is not null;
            if (restoringEntity)
            {
                await DeleteTombstoneAsync(connection, transaction, incoming.Id, "progress_nodes", at, ct);
            }

            var local = await ReadProgressNodeAsync(connection, transaction, incoming.Id, ct);
            if (local is null)
            {
                await UpsertProgressNodeAsync(connection, transaction, incoming, ct, currentGeneration);
                RecordPeerProgressNodeCreate(collector, incoming, at, currentGeneration);
                await InsertAuditAsync(connection, transaction, at, "progress_nodes", incoming.Id, "", "create", "", JsonSerializer.Serialize(incoming), ct);
                counts.Added++;
            }
            else if (PeerWins(incoming.UpdatedAt, JsonSerializer.Serialize(incoming), local.UpdatedAt, JsonSerializer.Serialize(local))
                     && incoming != local)
            {
                // Legacy lock columns are ordinary payload data and never affect C2C LWW ordering.
                await UpsertProgressNodeAsync(connection, transaction, incoming, ct);
                if (restoringEntity)
                {
                    RecordEntityActive(collector, "progress_nodes", incoming.Id, at);
                }

                RecordPeerProgressNodeChanges(collector, local, incoming, at);
                await InsertAuditAsync(connection, transaction, at, "progress_nodes", incoming.Id, "*", "update", JsonSerializer.Serialize(local), JsonSerializer.Serialize(incoming), ct);
                counts.Updated++;
                counts.Conflicts++;
            }
            else if (restoringEntity)
            {
                RecordEntityActive(collector, "progress_nodes", incoming.Id, at);
            }
        }
    }

    private static async Task MergeDailyLogsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<DailyLog> incomingRows,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        foreach (var incoming in incomingRows)
        {
            var tombstone = await ReadTombstoneAsync(connection, transaction, incoming.Date, "daily_logs", ct);
            if (tombstone is not null && CompareMoments(tombstone.DeletedAt, incoming.ImportedAt) >= 0)
            {
                continue;
            }

            var restoringEntity = tombstone is not null;
            if (restoringEntity)
            {
                await DeleteTombstoneAsync(connection, transaction, incoming.Date, "daily_logs", at, ct);
            }

            var local = await ReadDailyLogAsync(connection, transaction, incoming.Date, ct);
            if (local is null)
            {
                await UpsertDailyLogAsync(connection, transaction, incoming, ct);
                RecordPeerDailyLogCreate(collector, incoming, at);
                await InsertAuditAsync(connection, transaction, at, "daily_logs", incoming.Date, "", "create", "", JsonSerializer.Serialize(incoming), ct);
                counts.Added++;
            }
            else if (PeerWins(incoming.ImportedAt, JsonSerializer.Serialize(incoming), local.ImportedAt, JsonSerializer.Serialize(local))
                     && incoming != local)
            {
                await UpsertDailyLogAsync(connection, transaction, incoming, ct);
                if (restoringEntity)
                {
                    RecordEntityActive(collector, "daily_logs", incoming.Date, at);
                }

                RecordPeerDailyLogChanges(collector, local, incoming, at);
                await InsertAuditAsync(connection, transaction, at, "daily_logs", incoming.Date, "*", "update", JsonSerializer.Serialize(local), JsonSerializer.Serialize(incoming), ct);
                counts.Updated++;
                counts.Conflicts++;
            }
            else if (restoringEntity)
            {
                RecordEntityActive(collector, "daily_logs", incoming.Date, at);
            }
        }
    }

    private static async Task MergeTimelineAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<TimelineEntry> incomingRows,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        foreach (var incoming in incomingRows)
        {
            if (!await ActiveItemExistsAsync(connection, transaction, incoming.ItemId, ct)
                || await TimelineExistsAsync(connection, transaction, incoming, ct))
            {
                continue;
            }

            // CR-031：v1 新时间线 tuple 分配本地 append op_id，同一值写 event_id。
            var eventId = collector.AddTimelineAppend(
                incoming.ItemId,
                incoming.At,
                incoming.ByEnd,
                incoming.Action,
                incoming.Content,
                at);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO timeline(item_id, at, by_end, action, content, event_id)
                VALUES($itemId, $entryAt, $byEnd, $action, $content, $eventId)
                """;
            command.Parameters.AddWithValue("$itemId", incoming.ItemId);
            command.Parameters.AddWithValue("$entryAt", incoming.At);
            command.Parameters.AddWithValue("$byEnd", incoming.ByEnd);
            command.Parameters.AddWithValue("$action", incoming.Action);
            command.Parameters.AddWithValue("$content", incoming.Content);
            command.Parameters.AddWithValue("$eventId", eventId);
            await command.ExecuteNonQueryAsync(ct);
            await InsertAuditAsync(
                connection, transaction, at, "timeline", incoming.ItemId, "", "append", "",
                JsonSerializer.Serialize(incoming), ct);
            counts.TimelineAdded++;
        }
    }

    private static async Task MergeTombstonesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        IReadOnlyList<TombstoneEntry> incomingRows,
        string at,
        MergeCounts counts,
        CancellationToken ct)
    {
        foreach (var incoming in incomingRows)
        {
            if (incoming.Table is not ("items" or "recurrences" or "progress_nodes" or "daily_logs"))
            {
                throw new ArgumentException($"不支持的墓碑表 '{incoming.Table}'。");
            }

            var rowClock = await ReadRowClockAsync(connection, transaction, incoming.Table, incoming.Id, ct);
            if (rowClock is not null && CompareMoments(incoming.DeletedAt, rowClock) <= 0)
            {
                continue;
            }

            var local = await ReadTombstoneAsync(connection, transaction, incoming.Id, incoming.Table, ct);
            if (local is not null && CompareMoments(incoming.DeletedAt, local.DeletedAt) <= 0)
            {
                continue;
            }

            await UpsertTombstoneAsync(connection, transaction, incoming, ct);
            await InsertAuditAsync(
                connection, transaction, at, "tombstones", incoming.Id, incoming.Table,
                local is null ? "create" : "update",
                local is null ? "" : JsonSerializer.Serialize(local),
                JsonSerializer.Serialize(incoming), ct);
            collector.AddRegister(
                incoming.Table,
                incoming.Id,
                "$entity",
                "delete",
                JsonSerializer.SerializeToElement((object?)null),
                at);

            if (rowClock is null)
            {
                continue;
            }

            if (incoming.Table == "items")
            {
                await ExecuteAsync(
                    connection, transaction,
                    "UPDATE items SET archived=1 WHERE id=$id AND archived<>1", ct,
                    ("$id", incoming.Id));
            }
            else
            {
                var key = incoming.Table == "daily_logs" ? "date" : "id";
                await ExecuteAsync(
                    connection, transaction,
                    $"DELETE FROM {incoming.Table} WHERE {key}=$id", ct,
                    ("$id", incoming.Id));
            }

            await InsertAuditAsync(
                connection, transaction, at, incoming.Table, incoming.Id, "", "delete",
                rowClock, incoming.DeletedAt, ct);
            counts.Deleted++;
            counts.Conflicts++;
        }
    }

    /// <summary>CR-031：设计 31 §5.1 的 items 冻结复制面（不含派生/本地字段）。</summary>
    private static readonly HashSet<string> ReplicatedItemFieldSet = new(StringComparer.Ordinal)
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static void RecordPeerItemCreate(ReplicationCollector collector, SiteItem item, string at)
    {
        collector.AddRegister(
            "items",
            item.Id,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);
        AddItemRegister(collector, item.Id, "item_type", item.ItemType, at);
        AddItemRegister(collector, item.Id, "text", item.Text, at);
        AddItemRegister(collector, item.Id, "photos", item.Photos, at);
        AddItemRegister(collector, item.Id, "created_at", item.CreatedAt, at);
        AddItemRegister(collector, item.Id, "created_by", item.CreatedBy, at);
        AddItemRegister(collector, item.Id, "site_area", item.SiteArea, at);
        AddItemRegister(collector, item.Id, "linked_node", item.LinkedNode, at);
        AddItemRegister(collector, item.Id, "tags", item.Tags, at);
        AddItemRegister(collector, item.Id, "status", item.Status, at);
        AddItemRegister(collector, item.Id, "due_at", item.DueAt, at);
        AddItemRegister(collector, item.Id, "remind_at", item.RemindAt, at);
        AddItemRegister(collector, item.Id, "priority", item.Priority, at);
        AddItemRegister(collector, item.Id, "owner", item.Owner, at);
        AddItemRegister(collector, item.Id, "assigner", item.Assigner, at);
        AddItemRegister(collector, item.Id, "next_action", item.NextAction, at);
        AddItemRegister(collector, item.Id, "next_steps", item.NextSteps, at);
        AddItemRegister(collector, item.Id, "needs_report", item.NeedsReport, at);
        AddItemRegister(collector, item.Id, "result", item.Result, at);
        AddItemRegister(collector, item.Id, "closed_at", item.ClosedAt, at);
        AddItemRegister(collector, item.Id, "closed_by", item.ClosedBy, at);
        AddItemRegister(collector, item.Id, "category", item.Category, at);
        AddItemRegister(collector, item.Id, "severity", item.Severity, at);
        AddItemRegister(collector, item.Id, "rectify_photos", item.RectifyPhotos, at);
        AddItemRegister(collector, item.Id, "biz_type", item.BizType, at);
        AddItemRegister(collector, item.Id, "source_kind", item.SourceKind, at);
        AddItemRegister(collector, item.Id, "planned_date", item.PlannedDate, at);
        AddItemRegister(collector, item.Id, "archived", item.Archived, at);
        AddItemRegister(collector, item.Id, "promoted_to", item.PromotedTo, at);
        AddItemRegister(collector, item.Id, "promoted_from", item.PromotedFrom, at);
        AddItemRegister(collector, item.Id, "pending_decision", item.PendingDecision, at);
        AddItemRegister(collector, item.Id, "origin_ref", item.OriginRef, at);
    }

    private static void AddItemRegister(ReplicationCollector collector, string itemId, string field, object value, string at) =>
        collector.AddRegister(
            "items",
            itemId,
            field,
            "set",
            ReplicationSurface.ValueElement("items", field, value),
            at);

    private static void RecordEntityActive(
        ReplicationCollector collector,
        string table,
        string itemId,
        string at) =>
        collector.AddRegister(
            table,
            itemId,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);

    private static void RecordPeerRecurrenceCreate(ReplicationCollector collector, Recurrence recurrence, string at)
    {
        RecordEntityActive(collector, "recurrences", recurrence.Id, at);
        AddRecurrenceRegister(collector, recurrence.Id, "enabled", recurrence.Enabled, at);
        AddRecurrenceRegister(collector, recurrence.Id, "template", recurrence.Template, at);
        AddRecurrenceRegister(collector, recurrence.Id, "rule", recurrence.Rule, at);
        AddRecurrenceRegister(collector, recurrence.Id, "lead_days", recurrence.LeadDays, at);
        AddRecurrenceRegister(collector, recurrence.Id, "next_due", recurrence.NextDue, at);
        AddRecurrenceRegister(collector, recurrence.Id, "created_at", recurrence.CreatedAt, at);
    }

    private static void RecordPeerRecurrenceChanges(
        ReplicationCollector collector,
        Recurrence local,
        Recurrence incoming,
        string at)
    {
        AddChangedRegister(collector, "recurrences", incoming.Id, "enabled", local.Enabled, incoming.Enabled, at);
        AddChangedRegister(collector, "recurrences", incoming.Id, "template", local.Template, incoming.Template, at);
        AddChangedRegister(collector, "recurrences", incoming.Id, "rule", local.Rule, incoming.Rule, at);
        AddChangedRegister(collector, "recurrences", incoming.Id, "lead_days", local.LeadDays, incoming.LeadDays, at);
        AddChangedRegister(collector, "recurrences", incoming.Id, "next_due", local.NextDue, incoming.NextDue, at);
        AddChangedRegister(collector, "recurrences", incoming.Id, "created_at", local.CreatedAt, incoming.CreatedAt, at);
    }

    private static void AddRecurrenceRegister(
        ReplicationCollector collector,
        string recurrenceId,
        string field,
        object value,
        string at) =>
        collector.AddRegister(
            "recurrences",
            recurrenceId,
            field,
            "set",
            ReplicationSurface.ValueElement("recurrences", field, value),
            at);

    /// <summary>
    /// CR-034 6.3：v1 merge 创建 progress_nodes 的完整 create batch（$entity + 20 字段）；
    /// current generation 存在时归属当前代——物理行写当前 ID，batch 内额外发 plan_generation_id 锚
    /// （值等于当前代），构成接收端 21 字段完整 create batch；无 marker 维持 legacy、零锚 op。
    /// </summary>
    private static void RecordPeerProgressNodeCreate(
        ReplicationCollector collector,
        ProgressNode node,
        string at,
        string? currentGeneration)
    {
        RecordEntityActive(collector, "progress_nodes", node.Id, at);
        if (currentGeneration is not null)
        {
            collector.AddRegister(
                "progress_nodes",
                node.Id,
                "plan_generation_id",
                "set",
                JsonSerializer.SerializeToElement(currentGeneration),
                at);
        }

        AddNodeRegister(collector, node.Id, "sequence", node.Sequence, at);
        AddNodeRegister(collector, node.Id, "title", node.Title, at);
        AddNodeRegister(collector, node.Id, "level1", node.Level1, at);
        AddNodeRegister(collector, node.Id, "unit", node.Unit, at);
        AddNodeRegister(collector, node.Id, "workface", node.Workface, at);
        AddNodeRegister(collector, node.Id, "hierarchy", node.Hierarchy, at);
        AddNodeRegister(collector, node.Id, "is_summary", node.IsSummary, at);
        AddNodeRegister(collector, node.Id, "is_leaf", node.IsLeaf, at);
        AddNodeRegister(collector, node.Id, "status", node.Status, at);
        AddNodeRegister(collector, node.Id, "planned_start", node.PlannedStart, at);
        AddNodeRegister(collector, node.Id, "target_finish", node.TargetFinish, at);
        AddNodeRegister(collector, node.Id, "latest_progress", node.LatestProgress, at);
        AddNodeRegister(collector, node.Id, "actual_finish_date", node.ActualFinishDate, at);
        AddNodeRegister(collector, node.Id, "delay_reason", node.DelayReason, at);
        AddNodeRegister(collector, node.Id, "impact_assessment", node.ImpactAssessment, at);
        AddNodeRegister(collector, node.Id, "recovery_action", node.RecoveryAction, at);
        AddNodeRegister(collector, node.Id, "delay_note", node.DelayNote, at);
        AddNodeRegister(collector, node.Id, "needs_report", node.NeedsReport, at);
        AddNodeRegister(collector, node.Id, "gantt", node.Gantt, at);
        AddNodeRegister(collector, node.Id, "source", node.Source, at);
    }

    private static void RecordPeerProgressNodeChanges(
        ReplicationCollector collector,
        ProgressNode local,
        ProgressNode incoming,
        string at)
    {
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "sequence", local.Sequence, incoming.Sequence, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "title", local.Title, incoming.Title, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "level1", local.Level1, incoming.Level1, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "unit", local.Unit, incoming.Unit, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "workface", local.Workface, incoming.Workface, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "hierarchy", local.Hierarchy, incoming.Hierarchy, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "is_summary", local.IsSummary, incoming.IsSummary, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "is_leaf", local.IsLeaf, incoming.IsLeaf, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "status", local.Status, incoming.Status, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "planned_start", local.PlannedStart, incoming.PlannedStart, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "target_finish", local.TargetFinish, incoming.TargetFinish, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "latest_progress", local.LatestProgress, incoming.LatestProgress, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "actual_finish_date", local.ActualFinishDate, incoming.ActualFinishDate, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "delay_reason", local.DelayReason, incoming.DelayReason, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "impact_assessment", local.ImpactAssessment, incoming.ImpactAssessment, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "recovery_action", local.RecoveryAction, incoming.RecoveryAction, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "delay_note", local.DelayNote, incoming.DelayNote, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "needs_report", local.NeedsReport, incoming.NeedsReport, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "gantt", local.Gantt, incoming.Gantt, at);
        AddChangedRegister(collector, "progress_nodes", incoming.Id, "source", local.Source, incoming.Source, at);
    }

    private static void AddNodeRegister(ReplicationCollector collector, string nodeId, string field, object value, string at) =>
        collector.AddRegister(
            "progress_nodes",
            nodeId,
            field,
            "set",
            ReplicationSurface.ValueElement("progress_nodes", field, value),
            at);

    private static void RecordPeerDailyLogCreate(ReplicationCollector collector, DailyLog log, string at)
    {
        RecordEntityActive(collector, "daily_logs", log.Date, at);
        collector.AddRegister(
            "daily_logs", log.Date, "front", "set",
            ReplicationSurface.ValueElement("daily_logs", "front", log.Front), at);
        collector.AddRegister(
            "daily_logs", log.Date, "sections", "set",
            ReplicationSurface.ValueElement("daily_logs", "sections", log.Sections), at);
        collector.AddRegister(
            "daily_logs", log.Date, "src_mtime", "set",
            ReplicationSurface.ValueElement("daily_logs", "src_mtime", log.SourceModifiedTime), at);
        collector.AddRegister(
            "daily_logs", log.Date, "imported_at", "set",
            ReplicationSurface.ValueElement("daily_logs", "imported_at", log.ImportedAt), at);
    }

    private static void RecordPeerDailyLogChanges(
        ReplicationCollector collector,
        DailyLog local,
        DailyLog incoming,
        string at)
    {
        AddChangedRegister(collector, "daily_logs", incoming.Date, "front", local.Front, incoming.Front, at);
        AddChangedRegister(collector, "daily_logs", incoming.Date, "sections", local.Sections, incoming.Sections, at);
        AddChangedRegister(collector, "daily_logs", incoming.Date, "src_mtime", local.SourceModifiedTime, incoming.SourceModifiedTime, at);
        AddChangedRegister(collector, "daily_logs", incoming.Date, "imported_at", local.ImportedAt, incoming.ImportedAt, at);
    }

    private static void AddChangedRegister(
        ReplicationCollector collector,
        string table,
        string itemId,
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
            table,
            itemId,
            field,
            "set",
            ReplicationSurface.ValueElement(table, field, newValue),
            at);
    }

    private async Task<int> RelayNewItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SiteItem item,
        string at,
        CancellationToken ct)
    {
        if (!IsClosureItem(item) || !string.IsNullOrWhiteSpace(item.OriginRef))
        {
            return 0;
        }

        var count = 0;
        if (!string.IsNullOrWhiteSpace(item.PromotedFrom))
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "promote", item.Id,
                JsonSerializer.Serialize(new
                {
                    from_note = item.PromotedFrom,
                    text = item.Text,
                    due_at = item.DueAt,
                }), ct);
            if (!string.IsNullOrWhiteSpace(item.RemindAt))
            {
                count += await QueuePhoneEventAsync(
                    connection, transaction, at, "remind", item.Id,
                    JsonSerializer.Serialize(new
                    {
                        remind_at = item.RemindAt,
                        remind_updated_at = item.RemindUpdatedAt,
                    }), ct);
            }
        }
        else
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "create", item.Id,
                JsonSerializer.Serialize(new
                {
                    text = item.Text,
                    item_type = item.ItemType,
                    due_at = item.DueAt,
                    remind_at = item.RemindAt,
                }), ct);
        }

        if (IsClosed(item))
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "close", DownlinkId(item),
                JsonSerializer.Serialize(new { closed_at = item.ClosedAt, result = item.Result }), ct);
        }

        return count;
    }

    private static async Task<int> RelayItemChangesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SiteItem oldItem,
        SiteItem newItem,
        IReadOnlySet<string> changedFields,
        string at,
        CancellationToken ct)
    {
        if (!IsClosureItem(newItem))
        {
            return 0;
        }

        var count = 0;
        if (changedFields.Overlaps(["due_at", "due_updated_at"]))
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "due", DownlinkId(newItem),
                JsonSerializer.Serialize(new
                {
                    due_at = newItem.DueAt,
                    due_updated_at = newItem.DueUpdatedAt,
                }), ct);
        }

        if (changedFields.Overlaps(["remind_at", "remind_updated_at"]))
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "remind", DownlinkId(newItem),
                JsonSerializer.Serialize(new
                {
                    remind_at = newItem.RemindAt,
                    remind_updated_at = newItem.RemindUpdatedAt,
                }), ct);
        }

        if (!IsClosed(oldItem)
            && IsClosed(newItem)
            && await HasPhoneCounterpartAsync(connection, transaction, newItem, ct))
        {
            count += await QueuePhoneEventAsync(
                connection, transaction, at, "close", DownlinkId(newItem),
                JsonSerializer.Serialize(new { closed_at = newItem.ClosedAt, result = newItem.Result }), ct);
        }

        return count;
    }

    private static async Task<int> QueuePhoneEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string eventName,
        string itemId,
        string payload,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO sync_outbox(at, event, item_id, payload, delivered)
            VALUES($at, $event, $itemId, $payload, 0)
            """,
            ct,
            ("$at", at), ("$event", eventName), ("$itemId", itemId), ("$payload", payload));
        await InsertAuditAsync(
            connection, transaction, at, "sync_outbox", itemId, eventName, "create", "", payload, ct);
        return 1;
    }

    private static async Task<bool> HasPhoneCounterpartAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SiteItem item,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(item.OriginRef)
            || string.Equals(item.CreatedBy, "sj", StringComparison.Ordinal)
            || !string.IsNullOrWhiteSpace(item.PromotedFrom))
        {
            return true;
        }

        return await ScalarLongAsync(
            connection,
            transaction,
            """
            SELECT EXISTS(
              SELECT 1 FROM sync_outbox
              WHERE item_id=$itemId AND event IN ('create', 'promote'))
            """,
            ct,
            ("$itemId", item.Id)) == 1;
    }

    private static async Task<SiteItem?> ReadItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {string.Join(", ", ItemColumns)} FROM items WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new SiteItem
        {
            Id = Text(reader, 0), ItemType = Text(reader, 1), Text = Text(reader, 2), Photos = Text(reader, 3),
            CreatedAt = Text(reader, 4), CreatedBy = Text(reader, 5), SiteArea = Text(reader, 6), LinkedNode = Text(reader, 7),
            Tags = Text(reader, 8), UpdatedAt = Text(reader, 9), Status = Text(reader, 10), DueAt = Text(reader, 11),
            DueUpdatedAt = Text(reader, 12), RemindAt = Text(reader, 13), RemindUpdatedAt = Text(reader, 14),
            Priority = Text(reader, 15), Owner = Text(reader, 16), Assigner = Text(reader, 17), NextAction = Text(reader, 18),
            NextSteps = Text(reader, 19), NeedsReport = Integer(reader, 20), Result = Text(reader, 21), ClosedAt = Text(reader, 22),
            ClosedBy = Text(reader, 23), Category = Text(reader, 24), Severity = Text(reader, 25), RectifyPhotos = Text(reader, 26),
            BizType = Text(reader, 27), SourceKind = Text(reader, 28), PlannedDate = Text(reader, 29), Archived = Integer(reader, 30),
            PromotedTo = Text(reader, 31), PromotedFrom = Text(reader, 32), PendingDecision = Integer(reader, 33),
            OriginRef = Text(reader, 34), SyncRev = Integer(reader, 35),
        };
    }

    private static async Task InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SiteItem item,
        CancellationToken ct)
    {
        var values = ItemValues(item);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO items({string.Join(", ", ItemColumns)}) VALUES({string.Join(", ", ItemColumns.Select(column => "$" + column))})";
        foreach (var column in ItemColumns) command.Parameters.AddWithValue("$" + column, values[column]);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpdateItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SiteItem item,
        CancellationToken ct)
    {
        var values = ItemValues(item);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE items SET {string.Join(", ", ItemColumns.Skip(1).Select(column => column + "=$" + column))} WHERE id=$id";
        foreach (var column in ItemColumns) command.Parameters.AddWithValue("$" + column, values[column]);
        if (await command.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException($"合并事项 '{item.Id}' 失败。");
    }

    private static Dictionary<string, object> ItemValues(SiteItem item) => new(StringComparer.Ordinal)
    {
        ["id"] = item.Id, ["item_type"] = item.ItemType, ["text"] = item.Text, ["photos"] = item.Photos,
        ["created_at"] = item.CreatedAt, ["created_by"] = item.CreatedBy, ["site_area"] = item.SiteArea,
        ["linked_node"] = item.LinkedNode, ["tags"] = item.Tags, ["updated_at"] = item.UpdatedAt,
        ["status"] = item.Status, ["due_at"] = item.DueAt, ["due_updated_at"] = item.DueUpdatedAt,
        ["remind_at"] = item.RemindAt, ["remind_updated_at"] = item.RemindUpdatedAt,
        ["priority"] = item.Priority, ["owner"] = item.Owner, ["assigner"] = item.Assigner,
        ["next_action"] = item.NextAction, ["next_steps"] = item.NextSteps, ["needs_report"] = item.NeedsReport,
        ["result"] = item.Result, ["closed_at"] = item.ClosedAt, ["closed_by"] = item.ClosedBy,
        ["category"] = item.Category, ["severity"] = item.Severity, ["rectify_photos"] = item.RectifyPhotos,
        ["biz_type"] = item.BizType, ["source_kind"] = item.SourceKind, ["planned_date"] = item.PlannedDate,
        ["archived"] = item.Archived, ["promoted_to"] = item.PromotedTo, ["promoted_from"] = item.PromotedFrom,
        ["pending_decision"] = item.PendingDecision, ["origin_ref"] = item.OriginRef, ["sync_rev"] = item.SyncRev,
    };

    private static List<FieldChange> ItemChanges(SiteItem oldItem, SiteItem newItem)
    {
        var oldValues = ItemValues(oldItem);
        var newValues = ItemValues(newItem);
        return ItemColumns.Skip(1)
            .Where(column => !Equals(oldValues[column], newValues[column]))
            .Select(column => new FieldChange(column, Invariant(oldValues[column]), Invariant(newValues[column])))
            .ToList();
    }

    private static async Task<Recurrence?> ReadRecurrenceAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, enabled, template, rule, lead_days, next_due, created_at FROM recurrences WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Recurrence { Id = Text(reader, 0), Enabled = Integer(reader, 1), Template = Text(reader, 2), Rule = Text(reader, 3), LeadDays = Integer(reader, 4), NextDue = Text(reader, 5), CreatedAt = Text(reader, 6) }
            : null;
    }

    private static Task UpsertRecurrenceAsync(SqliteConnection connection, SqliteTransaction transaction, Recurrence row, CancellationToken ct) =>
        ExecuteAsync(connection, transaction,
            """
            INSERT INTO recurrences(id, enabled, template, rule, lead_days, next_due, created_at)
            VALUES($id, $enabled, $template, $rule, $leadDays, $nextDue, $createdAt)
            ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled, template=excluded.template,
              rule=excluded.rule, lead_days=excluded.lead_days, next_due=excluded.next_due,
              created_at=excluded.created_at
            """, ct,
            ("$id", row.Id), ("$enabled", row.Enabled), ("$template", row.Template), ("$rule", row.Rule),
            ("$leadDays", row.LeadDays), ("$nextDue", row.NextDue), ("$createdAt", row.CreatedAt));

    private static async Task<ProgressNode?> ReadProgressNodeAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {string.Join(", ", ProgressColumns)} FROM progress_nodes WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ProgressNode
        {
            Id = Text(reader, 0), Sequence = Text(reader, 1), Title = Text(reader, 2), Level1 = Text(reader, 3), Unit = Text(reader, 4),
            Workface = Text(reader, 5), Hierarchy = Text(reader, 6), IsSummary = Integer(reader, 7), IsLeaf = Integer(reader, 8),
            Status = Text(reader, 9), PlannedStart = Text(reader, 10), TargetFinish = Text(reader, 11), LatestProgress = Text(reader, 12),
            ActualFinishDate = Text(reader, 13), UpdatedAt = Text(reader, 14), DelayReason = Text(reader, 15),
            ImpactAssessment = Text(reader, 16), RecoveryAction = Text(reader, 17), DelayNote = Text(reader, 18),
            NeedsReport = Integer(reader, 19), Gantt = Text(reader, 20), Source = Text(reader, 21), Locked = Integer(reader, 22),
            LockedAt = Text(reader, 23), LockedBy = Text(reader, 24),
        };
    }

    /// <summary>
    /// progress_nodes upsert。CR-034 6.3：generationForCreate 只用于 v1 merge 创建新节点时
    /// 写入物理 plan_generation_id；ON CONFLICT 更新分支绝不写该列（更新现有节点保留本地物理 generation，
    /// 不接受远端覆盖——v1 JSON 本身也不携带该字段）。
    /// </summary>
    private static async Task UpsertProgressNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProgressNode row,
        CancellationToken ct,
        string? generationForCreate = null)
    {
        var values = new object[]
        {
            row.Id, row.Sequence, row.Title, row.Level1, row.Unit, row.Workface, row.Hierarchy, row.IsSummary,
            row.IsLeaf, row.Status, row.PlannedStart, row.TargetFinish, row.LatestProgress, row.ActualFinishDate,
            row.UpdatedAt, row.DelayReason, row.ImpactAssessment, row.RecoveryAction, row.DelayNote, row.NeedsReport,
            row.Gantt, row.Source, row.Locked, row.LockedAt, row.LockedBy,
        };
        var insertColumns = ProgressColumns;
        var insertValues = values;
        if (generationForCreate is not null)
        {
            insertColumns = ProgressColumns.Append("plan_generation_id").ToArray();
            insertValues = values.Append(generationForCreate).ToArray();
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO progress_nodes({string.Join(", ", insertColumns)}) VALUES({string.Join(", ", insertColumns.Select(column => "$" + column))}) " +
                              $"ON CONFLICT(id) DO UPDATE SET {string.Join(", ", ProgressColumns.Skip(1).Select(column => column + "=excluded." + column))}";
        for (var index = 0; index < insertColumns.Length; index++)
        {
            command.Parameters.AddWithValue("$" + insertColumns[index], insertValues[index]);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<DailyLog?> ReadDailyLogAsync(SqliteConnection connection, SqliteTransaction transaction, string date, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT date, front, sections, src_mtime, imported_at FROM daily_logs WHERE date=$date";
        command.Parameters.AddWithValue("$date", date);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new DailyLog { Date = Text(reader, 0), Front = Text(reader, 1), Sections = Text(reader, 2), SourceModifiedTime = reader.IsDBNull(3) ? 0 : reader.GetDouble(3), ImportedAt = Text(reader, 4) }
            : null;
    }

    private static Task UpsertDailyLogAsync(SqliteConnection connection, SqliteTransaction transaction, DailyLog row, CancellationToken ct) =>
        ExecuteAsync(connection, transaction,
            """
            INSERT INTO daily_logs(date, front, sections, src_mtime, imported_at)
            VALUES($date, $front, $sections, $mtime, $importedAt)
            ON CONFLICT(date) DO UPDATE SET front=excluded.front, sections=excluded.sections,
              src_mtime=excluded.src_mtime, imported_at=excluded.imported_at
            """, ct,
            ("$date", row.Date), ("$front", row.Front), ("$sections", row.Sections),
            ("$mtime", row.SourceModifiedTime), ("$importedAt", row.ImportedAt));

    private static async Task<TombstoneEntry?> ReadTombstoneAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, tbl, deleted_at, by_device FROM tombstones WHERE id=$id AND tbl=$table";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$table", table);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new TombstoneEntry { Id = Text(reader, 0), Table = Text(reader, 1), DeletedAt = Text(reader, 2), ByDevice = Text(reader, 3) }
            : null;
    }

    private static Task UpsertTombstoneAsync(SqliteConnection connection, SqliteTransaction transaction, TombstoneEntry row, CancellationToken ct) =>
        ExecuteAsync(connection, transaction,
            """
            INSERT INTO tombstones(id, tbl, deleted_at, by_device)
            VALUES($id, $table, $deletedAt, $byDevice)
            ON CONFLICT(tbl, id) DO UPDATE SET deleted_at=excluded.deleted_at,
              by_device=excluded.by_device
            """, ct,
            ("$id", row.Id), ("$table", row.Table), ("$deletedAt", row.DeletedAt), ("$byDevice", row.ByDevice));

    private static async Task DeleteTombstoneAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id, string table, string at, CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, "DELETE FROM tombstones WHERE id=$id AND tbl=$table", ct, ("$id", id), ("$table", table));
        await InsertAuditAsync(connection, transaction, at, "tombstones", id, table, "delete", "tombstone", "live", ct);
    }

    private static async Task<string?> ReadRowClockAsync(
        SqliteConnection connection, SqliteTransaction transaction, string table, string id, CancellationToken ct)
    {
        var (key, clock) = table switch
        {
            "items" => ("id", "updated_at"),
            "recurrences" => ("id", "created_at"),
            "progress_nodes" => ("id", "updated_at"),
            "daily_logs" => ("date", "imported_at"),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {clock} FROM {table} WHERE {key}=$id";
        command.Parameters.AddWithValue("$id", id);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ActiveItemExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string itemId, CancellationToken ct) =>
        await ScalarLongAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM items WHERE id=$id AND archived=0)", ct, ("$id", itemId)) == 1;

    private static async Task<bool> TimelineExistsAsync(SqliteConnection connection, SqliteTransaction transaction, TimelineEntry row, CancellationToken ct) =>
        await ScalarLongAsync(connection, transaction,
            """
            SELECT EXISTS(
              SELECT 1 FROM timeline
              WHERE item_id=$itemId AND at=$at AND by_end=$byEnd AND action=$action AND content=$content)
            """, ct,
            ("$itemId", row.ItemId), ("$at", row.At), ("$byEnd", row.ByEnd),
            ("$action", row.Action), ("$content", row.Content)) == 1;

    private static async Task<int> ReadCursorAsync(
        SqliteConnection connection, SqliteTransaction transaction, string peerId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", CursorKey(peerId));
        var value = await command.ExecuteScalarAsync(ct);
        return value is not null && value is not DBNull
               && int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cursor)
            ? cursor
            : 0;
    }

    private static Task WriteCursorAsync(
        SqliteConnection connection, SqliteTransaction transaction, string peerId, int cursor, CancellationToken ct) =>
        ExecuteAsync(connection, transaction,
            """
            INSERT INTO meta(k, v) VALUES($key, $value)
            ON CONFLICT(k) DO UPDATE SET v=excluded.v
            """, ct,
            ("$key", CursorKey(peerId)), ("$value", cursor.ToString(CultureInfo.InvariantCulture)));

    private static string CursorKey(string peerId) => $"peer_cursor:{peerId}";

    private static async Task InsertAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string table,
        string itemId,
        string field,
        string operation,
        string oldValue,
        string newValue,
        CancellationToken ct) =>
        await ExecuteAsync(connection, transaction,
            """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, 'win-c2c', $table, $itemId, $field, $operation, $oldValue, $newValue, 'success', $batchId)
            """, ct,
            ("$at", at), ("$table", table), ("$itemId", itemId), ("$field", field),
            ("$operation", operation), ("$oldValue", oldValue), ("$newValue", newValue),
            ("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction)));

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static PeerEndpointState ParseState(string peerJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerJson);
        try
        {
            return JsonSerializer.Deserialize<PeerEndpointState>(peerJson, JsonOptions)
                   ?? throw new ArgumentException("对端端点文件为空。");
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("对端端点文件 JSON 无效。", nameof(peerJson), exception);
        }
    }

    private static void ValidateState(PeerEndpointState state)
    {
        if (!string.Equals(state.SchemaVersion, "1.0", StringComparison.Ordinal))
            throw new ArgumentException($"不支持的端点 schema_version '{state.SchemaVersion}'。");
        ArgumentException.ThrowIfNullOrWhiteSpace(state.DeviceId);
        if (state.SyncRevWatermark < 0) throw new ArgumentException("sync_rev_watermark 不能为负数。");
        EnsureUnique(state.Items.Select(row => row.Id), "items");
        EnsureUnique(state.Recurrences.Select(row => row.Id), "recurrences");
        EnsureUnique(state.ProgressNodes.Select(row => row.Id), "progress_nodes");
        EnsureUnique(state.DailyLogs.Select(row => row.Date), "daily_logs");

        // CR-021：墓碑主键已是 (tbl, id)，唯一性必须按复合键判，不能按 id 判——
        // 同一个 id 出现在不同表是合法的（这正是本 CR 要修的 D2），按 id 判会误杀。
        // 用「表名长度:表名:id」做键：长度前缀让切分唯一，任何分隔符都拼不出假冲突。
        EnsureUnique(
            state.Tombstones.Select(row => $"{row.Table.Length}:{row.Table}:{row.Id}"),
            "tombstones");

        // CR-021：把墓碑表名白名单提到写门之前，脏载荷不必等进事务才被拒。
        // MergeTombstonesAsync 第 428-431 行那份同样的校验保留不动（纵深防御）。
        foreach (var table in state.Tombstones.Select(row => row.Table))
        {
            if (table is not ("items" or "recurrences" or "progress_nodes" or "daily_logs"))
            {
                throw new ArgumentException($"不支持的墓碑表 '{table}'。");
            }
        }

        foreach (var id in state.Items.Select(row => row.Id)
                     .Concat(state.Recurrences.Select(row => row.Id))
                     .Concat(state.ProgressNodes.Select(row => row.Id))
                     .Concat(state.DailyLogs.Select(row => row.Date))
                     .Concat(state.Tombstones.Select(row => row.Id)))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
        }
    }

    private static void EnsureUnique(IEnumerable<string> ids, string table)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Any(id => !seen.Add(id))) throw new ArgumentException($"对端 {table} 含重复主键。");
    }

    private static bool PeerWins(string peerClock, string peerTie, string localClock, string localTie)
    {
        var clock = CompareMoments(peerClock, localClock);
        return clock > 0 || (clock == 0 && string.CompareOrdinal(peerTie, localTie) > 0);
    }

    private static int CompareMoments(string left, string right)
    {
        var hasLeft = DateTimeOffset.TryParse(left, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var leftAt);
        var hasRight = DateTimeOffset.TryParse(right, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var rightAt);
        if (hasLeft && hasRight) return leftAt.CompareTo(rightAt);
        if (hasLeft) return 1;
        if (hasRight) return -1;
        return string.CompareOrdinal(left ?? "", right ?? "");
    }

    private static bool IsClosed(SiteItem item) => string.Equals(item.Status, "已闭环", StringComparison.Ordinal);
    private static bool IsClosureItem(SiteItem item) => item.ItemType is "issue" or "task";
    private static string DownlinkId(SiteItem item) => string.IsNullOrWhiteSpace(item.OriginRef) ? item.Id : item.OriginRef;
    private static string Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);
    private static int Integer(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetInt64(ordinal), CultureInfo.InvariantCulture);
    private static string Invariant(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    private sealed class MergeCounts
    {
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Deleted { get; set; }
        public int TimelineAdded { get; set; }
        public int Conflicts { get; set; }
        public int Relayed { get; set; }
    }

    private sealed record FieldChange(string Field, string OldValue, string NewValue);
}
