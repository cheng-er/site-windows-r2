using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// B2 protocol implementation. Remote bytes are parsed before any database transaction; each
/// inbound record then owns a short IMMEDIATE transaction so one malformed record cannot roll
/// back the rest of the snapshot. The shared write gate also coordinates B1's local writer.
/// </summary>
internal sealed class SqliteSyncService(
    SqliteConnectionFactory connections,
    IRemoteStore remoteStore,
    SyncOptions options) : ISyncService
{
    private const string ItemSelect = """
        SELECT id, item_type, text, photos, created_at, created_by, site_area, linked_node,
               tags, updated_at, status, due_at, due_updated_at, remind_at, remind_updated_at,
               priority, owner, assigner, next_action, next_steps, needs_report, result, closed_at,
               closed_by, category, severity, rectify_photos, biz_type, source_kind,
               planned_date, archived, promoted_to, promoted_from, pending_decision,
               origin_ref, sync_rev
        FROM items
        """;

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
    private static readonly HashSet<string> ReplicatedItemFieldSet = new(StringComparer.Ordinal)
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static readonly HashSet<string> IssueCategories = new(StringComparer.Ordinal)
    {
        "安全", "质量", "进度", "协调",
    };

    public async Task<IngestResult> IngestAsync(CancellationToken cancellationToken = default)
    {
        var accumulator = new IngestAccumulator();
        RemoteFile? uplink;
        try
        {
            uplink = await remoteStore.GetAsync(options.UplinkPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            accumulator.FileFailed = true;
            await RecordFailureAsync(
                "uplink",
                "上行文件读取失败。",
                "file",
                "win-ingest",
                accumulator,
                cancellationToken);
            return accumulator.ToResult();
        }

        if (uplink is null)
        {
            // 日报只是在上行快照缺席时的兜底来源；两者并行会重复创建事项，
            // 也会让较旧的日报内容覆盖采集端的当前状态。
            await IngestDailyLogsAsync(accumulator, extractItems: true, cancellationToken);
            return accumulator.ToResult();
        }

        accumulator.UplinkPresent = true;
        await IngestDailyLogsAsync(accumulator, extractItems: false, cancellationToken);
        UplinkSnapshot snapshot;
        try
        {
            snapshot = ParseUplinkSnapshot(uplink.Content);
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or ArgumentException)
        {
            accumulator.FileFailed = true;
            await RecordFailureAsync(
                "uplink",
                "上行文件无法解析。",
                "file",
                "win-ingest",
                accumulator,
                cancellationToken,
                countAsFailedItem: false);
            return accumulator.ToResult();
        }

        var closesById = new Dictionary<string, UplinkClose>(StringComparer.Ordinal);
        for (var index = 0; index < snapshot.RawRecentClosed.Count; index++)
        {
            var raw = snapshot.RawRecentClosed[index];
            var fallbackId = EntryId(raw, "recent_closed", index + 1);
            try
            {
                var close = ParseRecentClosed(raw, snapshot.GeneratedAt);
                closesById[close.ItemId] = close;
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException)
            {
                await RecordFailureAsync(
                    fallbackId,
                    "闭环回流条目格式无效。",
                    "recent_closed",
                    "win-sync",
                    accumulator,
                    cancellationToken);
            }
        }

        var incoming = new Dictionary<string, UplinkItem>(StringComparer.Ordinal);
        foreach (var raw in snapshot.RawItems.Select((value, index) => (Value: value, Index: index + 1)))
        {
            var fallbackId = EntryId(raw.Value, "items", raw.Index);
            try
            {
                var item = ParseUplinkItem(raw.Value, snapshot.GeneratedAt);
                if (item is null)
                {
                    accumulator.Skipped++;
                    continue;
                }

                var captureItem = item;
                if (item.Status == "已闭环" && closesById.ContainsKey(item.ItemId))
                {
                    // recent_closed is the closure authority and needs the win-sync audit source.
                    captureItem = item with { Status = null, Result = "", ClosedAt = "" };
                }

                var outcome = await ApplySourceItemAsync(
                    captureItem,
                    "win-ingest",
                    cancellationToken,
                    isPhoneUplink: true);
                accumulator.Add(outcome);
                incoming[item.ItemId] = item;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
            {
                await RecordFailureAsync(
                    fallbackId,
                    "上行事项格式或写入无效。",
                    "items",
                    "win-ingest",
                    accumulator,
                    cancellationToken);
            }
        }

        var successfulClosedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var close in closesById.Values)
        {
            try
            {
                var outcome = await ApplyClosureAsync(close, cancellationToken);
                accumulator.Add(outcome);
                successfulClosedIds.Add(close.ItemId);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                await RecordFailureAsync(
                    close.ItemId,
                    "闭环回流写入失败。",
                    "recent_closed",
                    "win-sync",
                    accumulator,
                    cancellationToken);
            }
        }

        try
        {
            accumulator.Acknowledged += await AcknowledgeOutboxAsync(
                incoming,
                successfulClosedIds,
                cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            await RecordFailureAsync(
                "sync_outbox",
                "下行确认处理失败。",
                "acknowledgement",
                "win-sync",
                accumulator,
                cancellationToken,
                countAsFailedItem: false);
        }

        return accumulator.ToResult();
    }

    public async Task<ExportResult> ExportAsync(CancellationToken cancellationToken = default)
    {
        var now = Now();
        var errors = new List<string>();
        var pending = await ReadPendingOutboxAsync(cancellationToken);
        var downlink = BuildDownlink(pending, now);
        var snapshot = await BuildMobileSnapshotAsync(cancellationToken);
        var downlinkSucceeded = false;
        var snapshotSucceeded = false;

        if (!remoteStore.IsWritable)
        {
            errors.Add("远端存储为只读，无法上传下行文件。");
            errors.Add("远端存储为只读，无法上传手机快照。");
        }
        else
        {
            try
            {
                await remoteStore.PutAsync(
                    options.DownlinkPath,
                    Encoding.UTF8.GetBytes(downlink),
                    "application/json; charset=utf-8",
                    cancellationToken);
                downlinkSucceeded = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add("下行文件上传失败。");
            }

            try
            {
                await remoteStore.PutAsync(
                    options.MobileSnapshotPath,
                    Encoding.UTF8.GetBytes(snapshot.Html),
                    "text/html; charset=utf-8",
                    cancellationToken);
                snapshotSucceeded = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add("手机快照上传失败。");
            }
        }

        // CR-063 T1 option 3：快照上传成功 = 手机确实看到了这批状态，此刻才可为空基线播种。
        // 只写 sj_last_status 一列，无审计、无复制记账；sj_last_status='' 守卫保证幂等且绝不覆盖活基线。
        if (snapshotSucceeded)
        {
            await SeedPhoneLastStatusFromSnapshotAsync(snapshot.Seeds, cancellationToken);
        }

        var pruned = await PruneDeliveredOutboxAsync(now, cancellationToken);
        return new ExportResult
        {
            EventsPackaged = pending.Count,
            PendingEvents = pending.Count,
            PrunedEvents = pruned,
            DownlinkPutSucceeded = downlinkSucceeded,
            MobileSnapshotPutSucceeded = snapshotSucceeded,
            Errors = errors,
        };
    }

    public async Task<SyncOnceResult> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var ingest = await IngestAsync(cancellationToken);
        var export = await ExportAsync(cancellationToken);
        return new SyncOnceResult(ingest, export);
    }

    private async Task IngestDailyLogsAsync(
        IngestAccumulator accumulator,
        bool extractItems,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<RemoteEntry> entries;
        try
        {
            entries = await remoteStore.ListAsync(options.RemoteRoot, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RecordFailureAsync(
                "daily_logs",
                "日报目录读取失败。",
                "daily_logs",
                "win-ingest",
                accumulator,
                cancellationToken,
                countAsFailedItem: false);
            return;
        }

        foreach (var entry in entries.Where(value => value.IsDirectory))
        {
            var dateText = Path.GetFileName(entry.Path.TrimEnd('/', '\\'));
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                continue;
            }

            try
            {
                var dailyPath = $"{options.RemoteRoot.TrimEnd('/')}/{dateText}/{dateText}.md";
                var file = await remoteStore.GetAsync(dailyPath, cancellationToken);
                if (file is null)
                {
                    continue;
                }

                var hash = Convert.ToHexString(SHA256.HashData(file.Content));
                if (await IsDailyHashCurrentAsync(dateText, hash, extractItems, cancellationToken))
                {
                    accumulator.Skipped++;
                    continue;
                }

                var day = ParseDailyDocument(file.Content, dateText, file.LastModified);
                var outcome = extractItems
                    ? await ApplyDailyDocumentAsync(day, hash, accumulator, cancellationToken)
                    : await IndexDailyDocumentAsync(day, hash, cancellationToken);
                accumulator.Add(outcome);
                accumulator.DailyLogsImported++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await RecordFailureAsync(
                    dateText,
                    "日报摄取失败。",
                    "daily_logs",
                    "win-ingest",
                    accumulator,
                    cancellationToken);
            }
        }
    }

    private static UplinkSnapshot ParseUplinkSnapshot(byte[] content)
    {
        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("上行 JSON 顶层必须为对象。");
        }

        var root = document.RootElement;
        var schemaVersion = GetRequiredString(root, "schema_version");
        if (!string.Equals(schemaVersion, "1.0", StringComparison.Ordinal))
        {
            throw new ArgumentException("不支持的上行 schema_version。");
        }

        var generatedAt = NormalizeDateTime(GetRequiredString(root, "generated_at"));
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("recent_closed", out var recentClosed) || recentClosed.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("上行 items 与 recent_closed 必须为数组。");
        }

        return new UplinkSnapshot(
            generatedAt,
            items.EnumerateArray().Select(value => value.Clone()).ToArray(),
            recentClosed.EnumerateArray().Select(value => value.Clone()).ToArray());
    }

    private static UplinkItem? ParseUplinkItem(JsonElement value, string generatedAt)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("上行事项必须为对象。");
        }

        var itemId = GetRequiredString(value, "id");
        var mappedType = MapItemType(GetRequiredString(value, "item_type"));
        if (mappedType is null)
        {
            return null;
        }

        var text = GetRequiredString(value, "text");
        var photos = TryReadPhotoArray(value, "photos", dateText: null, out var hasPhotos);
        var rectifyPhotos = TryReadPhotoArray(value, "rectify_photos", dateText: null, out var hasRectifyPhotos);
        var createdAt = value.TryGetProperty("created_at", out var createdAtValue)
            ? NormalizeDateTime(GetString(createdAtValue))
            : generatedAt;
        var category = value.TryGetProperty("category", out var categoryValue)
            ? GetString(categoryValue)
            : null;
        if (mappedType == "issue" && !string.IsNullOrWhiteSpace(category) && !IssueCategories.Contains(category))
        {
            throw new ArgumentException("上行 issue 分类无效。");
        }

        var status = mappedType == "note"
            ? null
            : MapStatus(value.TryGetProperty("status", out var statusValue) ? GetString(statusValue) : "OPEN");
        var dueAt = ReadTimestampField(value, "due_at");
        var dueUpdatedAt = ReadOptionalString(value, "due_updated_at");
        var remindAt = ReadTimestampField(value, "remind_at");
        var remindUpdatedAt = ReadOptionalString(value, "remind_updated_at");

        return new UplinkItem(
            itemId,
            mappedType,
            text,
            photos,
            hasPhotos,
            category,
            rectifyPhotos,
            hasRectifyPhotos,
            status,
            dueAt,
            dueUpdatedAt,
            remindAt,
            remindUpdatedAt,
            createdAt,
            generatedAt,
            "",
            "");
    }

    private static UplinkClose ParseRecentClosed(JsonElement value, string generatedAt)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("闭环回流必须为对象。");
        }

        var itemId = GetRequiredString(value, "id");
        var result = ReadOptionalString(value, "result");
        if (string.IsNullOrWhiteSpace(result))
        {
            result = "手机端已闭环（未填写说明）";
        }

        var closedAt = value.TryGetProperty("closed_at", out var closedAtValue)
            ? NormalizeDateTime(GetString(closedAtValue), generatedAt)
            : generatedAt;
        return new UplinkClose(itemId, result, closedAt);
    }

    private async Task<ApplyOutcome> ApplySourceItemAsync(
        UplinkItem incoming,
        string source,
        CancellationToken cancellationToken,
        bool isPhoneUplink)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var at = Now();
            var existing = await ReadItemByReferenceAsync(connection, transaction, incoming.ItemId, token);
            if (existing is null)
            {
                await InsertSourceItemAsync(connection, transaction, collector, incoming, source, at, token);
                if (isPhoneUplink && incoming.ItemType != "note" && incoming.Status is { } reported)
                {
                    await RecordPhoneLastStatusAsync(connection, transaction, incoming.ItemId, reported, token);
                }
                return new ApplyOutcome(1, 0, 1, incoming.Status == "已闭环" ? 1 : 0, 0);
            }

            if (existing.Archived != 0)
            {
                return new ApplyOutcome(Skipped: 1);
            }

            return await ApplySourceUpdateAsync(
                connection,
                transaction,
                collector,
                existing,
                incoming,
                source,
                at,
                token,
                isPhoneUplink);
        }, cancellationToken);
    }

    private async Task<ApplyOutcome> ApplyClosureAsync(UplinkClose close, CancellationToken cancellationToken)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemByReferenceAsync(connection, transaction, close.ItemId, token);
            if (existing is null || existing.Archived != 0 || existing.ItemType == "note")
            {
                return new ApplyOutcome(Skipped: 1);
            }

            if (string.Equals(existing.Status, "已闭环", StringComparison.Ordinal))
            {
                return new ApplyOutcome(Skipped: 1);
            }

            var at = Now();
            var values = ToValues(existing);
            values["status"] = "已闭环";
            values["result"] = close.Result;
            values["closed_at"] = close.ClosedAt;
            values["closed_by"] = "sj";
            values["updated_at"] = at;
            values["sync_rev"] = existing.SyncRev + 1;
            var fields = new List<string> { "status", "result", "closed_at", "closed_by" };
            if (existing.PendingDecision != 0)
            {
                values["pending_decision"] = 0;
                fields.Add("pending_decision");
            }

            fields.AddRange(["updated_at", "sync_rev"]);
            await UpdateItemAsync(connection, transaction, existing.Id, values, fields, token);
            foreach (var field in fields)
            {
                if (!ReplicatedItemFieldSet.Contains(field))
                {
                    continue;
                }

                collector.AddRegister(
                    "items",
                    existing.Id,
                    field,
                    "set",
                    ReplicationSurface.ValueElement("items", field, values[field]),
                    at);
            }

            await InsertTimelineAsync(connection, transaction, collector, existing.Id, at, "status", $"采集端闭环：{close.Result}", token);
            await InsertEditLogAsync(connection, transaction, at, "win-sync", "items", existing.Id, "status", "update", existing.Status, "已闭环", token);
            await InsertEditLogAsync(connection, transaction, at, "win-sync", "items", existing.Id, "result", "update", existing.Result, close.Result, token);
            await InsertEditLogAsync(connection, transaction, at, "win-sync", "items", existing.Id, "closed_at", "update", existing.ClosedAt, close.ClosedAt, token);
            await InsertEditLogAsync(connection, transaction, at, "win-sync", "items", existing.Id, "closed_by", "update", existing.ClosedBy, "sj", token);
            if (existing.PendingDecision != 0)
            {
                await InsertEditLogAsync(connection, transaction, at, "win-sync", "items", existing.Id, "pending_decision", "update", "1", "0", token);
            }

            return new ApplyOutcome(Updated: 1, TimelineAppended: 1, AutoClosed: 1);
        }, cancellationToken);
    }

    private async Task InsertSourceItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        UplinkItem incoming,
        string source,
        string at,
        CancellationToken cancellationToken)
    {
        var closing = string.Equals(incoming.Status, "已闭环", StringComparison.Ordinal);
        var result = closing && string.IsNullOrWhiteSpace(incoming.Result)
            ? "手机端已闭环（未填写说明）"
            : incoming.Result;
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = incoming.ItemId,
            ["item_type"] = incoming.ItemType,
            ["text"] = incoming.Text,
            ["photos"] = JsonSerializer.Serialize(incoming.Photos ?? Array.Empty<string>()),
            ["created_at"] = incoming.CreatedAt,
            ["created_by"] = "sj",
            ["site_area"] = "",
            ["linked_node"] = "",
            ["tags"] = "[]",
            ["updated_at"] = at,
            ["status"] = incoming.ItemType == "note" ? "" : incoming.Status ?? "未处理",
            ["due_at"] = incoming.ItemType == "note" ? "" : incoming.DueAt ?? "",
            ["due_updated_at"] = incoming.ItemType == "note" || string.IsNullOrWhiteSpace(incoming.DueAt)
                ? ""
                : EffectiveStamp(incoming.DueUpdatedAt, incoming.GeneratedAt),
            ["remind_at"] = incoming.ItemType == "note" ? "" : incoming.RemindAt ?? "",
            ["remind_updated_at"] = incoming.ItemType == "note" || string.IsNullOrWhiteSpace(incoming.RemindAt)
                ? ""
                : EffectiveStamp(incoming.RemindUpdatedAt, incoming.GeneratedAt),
            ["priority"] = incoming.ItemType == "note" ? "" : "跟进",
            ["owner"] = "",
            ["assigner"] = "",
            ["next_action"] = "",
            ["next_steps"] = "[]",
            ["needs_report"] = 0,
            ["result"] = closing ? result : "",
            ["closed_at"] = closing ? (string.IsNullOrWhiteSpace(incoming.ClosedAt) ? at : incoming.ClosedAt) : "",
            ["closed_by"] = closing ? "sj" : "",
            ["category"] = incoming.ItemType == "issue"
                ? (string.IsNullOrWhiteSpace(incoming.Category) ? "安全" : incoming.Category)
                : "",
            ["severity"] = incoming.ItemType == "issue" ? "一般" : "",
            ["rectify_photos"] = JsonSerializer.Serialize(incoming.RectifyPhotos ?? Array.Empty<string>()),
            ["biz_type"] = "",
            ["source_kind"] = "",
            ["planned_date"] = "",
            ["archived"] = 0,
            ["promoted_to"] = "",
            ["promoted_from"] = "",
            ["pending_decision"] = 0,
            ["origin_ref"] = "",
            ["sync_rev"] = 1,
        };

        await InsertItemAsync(connection, transaction, values, cancellationToken);
        // CR-031：手机/日报创建 = 完整创建批（$entity/set + 冻结字段），timeline 一并记录。
        collector.AddRegister(
            "items",
            incoming.ItemId,
            "$entity",
            "set",
            JsonSerializer.SerializeToElement(new { state = "active" }),
            at);
        foreach (var field in ReplicatedItemFieldSet)
        {
            collector.AddRegister(
                "items",
                incoming.ItemId,
                field,
                "set",
                ReplicationSurface.ValueElement("items", field, values[field]),
                at);
        }

        await InsertTimelineAsync(connection, transaction, collector, incoming.ItemId, incoming.CreatedAt, "create", incoming.Text, cancellationToken);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            source,
            "items",
            incoming.ItemId,
            "*",
            "create",
            "",
            JsonSerializer.Serialize(new { item_type = incoming.ItemType, text = incoming.Text }),
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(incoming.DueAt) && string.IsNullOrWhiteSpace(incoming.DueUpdatedAt))
        {
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                incoming.ItemId,
                at,
                "due",
                $"采集端提醒：无 → {incoming.DueAt}（戳缺失，按快照时间）",
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(incoming.RemindAt) && string.IsNullOrWhiteSpace(incoming.RemindUpdatedAt))
        {
            await InsertTimelineAsync(
                connection,
                transaction,
                collector,
                incoming.ItemId,
                at,
                "due",
                $"采集端提醒：无 → {incoming.RemindAt}（戳缺失，按快照时间）",
                cancellationToken);
        }
    }

    /// <summary>读手机上一次上报的中间态；空串=从未见过手机上报。</summary>
    private static async Task<string> ReadPhoneLastStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT sj_last_status FROM items WHERE id=$id";
        command.Parameters.AddWithValue("$id", itemId);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? "" : Convert.ToString(value) ?? "";
    }

    /// <summary>记下手机本轮上报的中间态。只写这一列，绝不碰 updated_at / sync_rev / 审计 / 时间线。</summary>
    private static async Task RecordPhoneLastStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        string status,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE items SET sj_last_status=$s WHERE id=$id AND sj_last_status<>$s";
        command.Parameters.AddWithValue("$id", itemId);
        command.Parameters.AddWithValue("$s", status);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<ApplyOutcome> ApplySourceUpdateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        SiteItem existing,
        UplinkItem incoming,
        string source,
        string at,
        CancellationToken cancellationToken,
        bool isPhoneUplink)
    {
        var values = ToValues(existing);
        var updateFields = new HashSet<string>(StringComparer.Ordinal);
        var fieldChanges = new List<FieldChange>();
        var timeline = new List<(string Action, string Content)>();
        var closedNow = false;

        if (!string.Equals(incoming.Text, existing.Text, StringComparison.Ordinal)
            && !await HasTimelineTextAsync(connection, transaction, existing.Id, incoming.Text, cancellationToken))
        {
            timeline.Add(("append_text", incoming.Text));
            fieldChanges.Add(new FieldChange("timeline", "", incoming.Text, "timeline", "append"));
        }

        if (incoming.HasPhotos)
        {
            var encoded = JsonSerializer.Serialize(incoming.Photos ?? Array.Empty<string>());
            if (!string.Equals(encoded, existing.Photos, StringComparison.Ordinal))
            {
                values["photos"] = encoded;
                updateFields.Add("photos");
                fieldChanges.Add(new FieldChange("photos", existing.Photos, encoded, "items", "update"));
                timeline.Add(("append_photo", $"采集端照片更新：{(incoming.Photos ?? Array.Empty<string>()).Count} 张"));
            }
        }

        if (existing.ItemType == "issue" && incoming.Category is { Length: > 0 } category
            && !string.Equals(category, existing.Category, StringComparison.Ordinal))
        {
            values["category"] = category;
            updateFields.Add("category");
            fieldChanges.Add(new FieldChange("category", existing.Category, category, "items", "update"));
            timeline.Add(("note", $"采集端分类：{existing.Category} → {category}"));
        }

        if (existing.ItemType == "issue" && incoming.HasRectifyPhotos)
        {
            var encoded = JsonSerializer.Serialize(incoming.RectifyPhotos ?? Array.Empty<string>());
            if (!string.Equals(encoded, existing.RectifyPhotos, StringComparison.Ordinal))
            {
                values["rectify_photos"] = encoded;
                updateFields.Add("rectify_photos");
                fieldChanges.Add(new FieldChange("rectify_photos", existing.RectifyPhotos, encoded, "items", "update"));
                timeline.Add(("append_photo", $"采集端整改照片更新：{(incoming.RectifyPhotos ?? Array.Empty<string>()).Count} 张"));
            }
        }

        if (existing.ItemType != "note" && incoming.Status is { } status)
        {
            if (status == "已闭环" && existing.Status != "已闭环")
            {
                var result = string.IsNullOrWhiteSpace(incoming.Result)
                    ? "手机端已闭环（未填写说明）"
                    : incoming.Result;
                var closedAt = string.IsNullOrWhiteSpace(incoming.ClosedAt) ? at : incoming.ClosedAt;
                values["status"] = status;
                values["result"] = result;
                values["closed_at"] = closedAt;
                values["closed_by"] = "sj";
                updateFields.UnionWith(["status", "result", "closed_at", "closed_by"]);
                fieldChanges.Add(new FieldChange("status", existing.Status, status, "items", "update"));
                fieldChanges.Add(new FieldChange("result", existing.Result, result, "items", "update"));
                fieldChanges.Add(new FieldChange("closed_at", existing.ClosedAt, closedAt, "items", "update"));
                fieldChanges.Add(new FieldChange("closed_by", existing.ClosedBy, "sj", "items", "update"));
                timeline.Add(("status", $"采集端闭环：{result}"));
                closedNow = true;
                if (existing.PendingDecision != 0)
                {
                    values["pending_decision"] = 0;
                    updateFields.Add("pending_decision");
                    fieldChanges.Add(new FieldChange("pending_decision", "1", "0", "items", "update"));
                }
            }
            else if (status != "已闭环" && existing.Status != "已闭环")
            {
                // CR-011 边沿触发：手机每轮重发全量快照，只有它自己改过才接受。
                if (!isPhoneUplink)
                {
                    if (status != existing.Status)
                    {
                        values["status"] = status;
                        updateFields.Add("status");
                        fieldChanges.Add(new FieldChange("status", existing.Status, status, "items", "update"));
                        timeline.Add(("status", $"采集端状态：{existing.Status} → {status}"));
                    }
                }
                else
                {
                    var lastReported = await ReadPhoneLastStatusAsync(
                        connection,
                        transaction,
                        existing.Id,
                        cancellationToken);
                    var phoneChanged = lastReported.Length > 0
                        && !string.Equals(status, lastReported, StringComparison.Ordinal);
                    if (phoneChanged && status != existing.Status)
                    {
                        values["status"] = status;
                        updateFields.Add("status");
                        fieldChanges.Add(new FieldChange("status", existing.Status, status, "items", "update"));
                        timeline.Add(("status", $"采集端状态：{existing.Status} → {status}"));
                    }
                }
            }
        }

        if (isPhoneUplink && existing.ItemType != "note" && incoming.Status is { } reported)
        {
            await RecordPhoneLastStatusAsync(connection, transaction, existing.Id, reported, cancellationToken);
        }

        if (existing.ItemType != "note")
        {
            ApplyTimeArbitration(
                "due",
                incoming.DueAt,
                incoming.DueUpdatedAt,
                incoming.GeneratedAt,
                existing.DueAt,
                existing.DueUpdatedAt,
                values,
                updateFields,
                fieldChanges,
                timeline);
            ApplyTimeArbitration(
                "remind",
                incoming.RemindAt,
                incoming.RemindUpdatedAt,
                incoming.GeneratedAt,
                existing.RemindAt,
                existing.RemindUpdatedAt,
                values,
                updateFields,
                fieldChanges,
                timeline);
        }

        if (updateFields.Count == 0 && timeline.Count == 0)
        {
            return new ApplyOutcome(Skipped: 1);
        }

        values["updated_at"] = at;
        values["sync_rev"] = existing.SyncRev + 1;
        updateFields.UnionWith(["updated_at", "sync_rev"]);
        await UpdateItemAsync(connection, transaction, existing.Id, values, updateFields, cancellationToken);
        // CR-031：只记录实际变化的冻结复制字段（due_at/remind_at 等）；派生戳不产操作。
        foreach (var field in updateFields)
        {
            if (!ReplicatedItemFieldSet.Contains(field))
            {
                continue;
            }

            collector.AddRegister(
                "items",
                existing.Id,
                field,
                "set",
                ReplicationSurface.ValueElement("items", field, values[field]),
                at);
        }

        foreach (var entry in timeline)
        {
            await InsertTimelineAsync(connection, transaction, collector, existing.Id, at, entry.Action, entry.Content, cancellationToken);
        }

        foreach (var change in fieldChanges)
        {
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                source,
                change.Table,
                existing.Id,
                change.Field,
                change.Operation,
                change.OldValue,
                change.NewValue,
                cancellationToken);
        }

        return new ApplyOutcome(Updated: 1, TimelineAppended: timeline.Count, AutoClosed: closedNow ? 1 : 0);
    }

    private static void ApplyTimeArbitration(
        string kind,
        string? incomingValue,
        string? incomingStamp,
        string generatedAt,
        string currentValue,
        string currentStamp,
        IDictionary<string, object> values,
        ISet<string> updateFields,
        ICollection<FieldChange> fieldChanges,
        ICollection<(string Action, string Content)> timeline)
    {
        // CR-004/007: empty and identical values are accepted as no-ops. Only an actual nonempty
        // difference enters last-write-wins arbitration.
        if (string.IsNullOrWhiteSpace(incomingValue) || string.Equals(incomingValue, currentValue, StringComparison.Ordinal))
        {
            return;
        }

        var effectiveStamp = EffectiveStamp(incomingStamp, generatedAt);
        var incomingMoment = ParseMoment(effectiveStamp);
        var currentMoment = ParseMoment(currentStamp);
        if (incomingMoment is null)
        {
            throw new ArgumentException("上行时间戳无效。");
        }

        if (currentMoment is not null && incomingMoment <= currentMoment)
        {
            return;
        }

        var valueField = kind == "due" ? "due_at" : "remind_at";
        var stampField = kind == "due" ? "due_updated_at" : "remind_updated_at";
        var missingStamp = string.IsNullOrWhiteSpace(incomingStamp);
        values[valueField] = incomingValue;
        values[stampField] = effectiveStamp;
        updateFields.Add(valueField);
        updateFields.Add(stampField);
        var suffix = missingStamp ? "（戳缺失，按快照时间）" : "";
        timeline.Add(("due", $"采集端提醒：{(string.IsNullOrWhiteSpace(currentValue) ? "无" : currentValue)} → {incomingValue}{suffix}"));
        fieldChanges.Add(new FieldChange(
            $"{valueField},{stampField}",
            JsonSerializer.Serialize(new Dictionary<string, string> { [valueField] = currentValue, [stampField] = currentStamp }),
            JsonSerializer.Serialize(new Dictionary<string, string> { [valueField] = incomingValue, [stampField] = effectiveStamp }),
            "items",
            missingStamp ? "fallback" : "update"));
    }

    private async Task<int> AcknowledgeOutboxAsync(
        IReadOnlyDictionary<string, UplinkItem> incoming,
        IReadOnlySet<string> closedIds,
        CancellationToken cancellationToken)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var acknowledged = 0;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT id, event, item_id, payload FROM sync_outbox WHERE delivered=0 ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync(token);
            var rows = new List<PendingOutboxRow>();
            while (await reader.ReadAsync(token))
            {
                rows.Add(new PendingOutboxRow(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }

            foreach (var row in rows)
            {
                incoming.TryGetValue(row.ItemId, out var item);
                var delivered = row.Event switch
                {
                    "create" or "promote" => item is not null,
                    "close" => closedIds.Contains(row.ItemId) || item?.Status == "已闭环",
                    "due" => item is not null && IsTimeEventAcknowledged(row.Payload, item, "due"),
                    "remind" => item is not null && IsTimeEventAcknowledged(row.Payload, item, "remind"),
                    _ => false,
                };
                if (!delivered)
                {
                    continue;
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE sync_outbox SET delivered=1 WHERE id=$id AND delivered=0";
                update.Parameters.AddWithValue("$id", row.Id);
                if (await update.ExecuteNonQueryAsync(token) != 1)
                {
                    continue;
                }

                await InsertEditLogAsync(
                    connection,
                    transaction,
                    Now(),
                    "win-sync",
                    "sync_outbox",
                    row.ItemId,
                    "delivered",
                    "update",
                    "0",
                    "1",
                    token);
                acknowledged++;
            }

            return acknowledged;
        }, cancellationToken);
    }

    private static bool IsTimeEventAcknowledged(string payload, UplinkItem incoming, string kind)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        var valueField = kind == "due" ? "due_at" : "remind_at";
        var stampField = kind == "due" ? "due_updated_at" : "remind_updated_at";
        var eventValue = ReadOptionalString(document.RootElement, valueField);
        var eventStamp = ReadOptionalString(document.RootElement, stampField);
        var incomingValue = kind == "due" ? incoming.DueAt : incoming.RemindAt;
        var incomingStamp = kind == "due" ? incoming.DueUpdatedAt : incoming.RemindUpdatedAt;
        var eventMoment = ParseMoment(eventStamp);
        var incomingMoment = ParseMoment(incomingStamp);
        return (incomingMoment is not null && eventMoment is not null && incomingMoment >= eventMoment)
            || string.Equals(incomingValue ?? "", eventValue, StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<PendingOutboxRow>> ReadPendingOutboxAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, event, item_id, payload
            FROM sync_outbox
            WHERE delivered=0
            ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<PendingOutboxRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new PendingOutboxRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        }

        return entries;
    }

    private static string BuildDownlink(IReadOnlyList<PendingOutboxRow> entries, string now)
    {
        var events = new List<object>();
        foreach (var entry in entries)
        {
            using var document = JsonDocument.Parse(entry.Payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("sync_outbox payload 无效。");
            }

            events.Add(new
            {
                @event = entry.Event,
                item_id = entry.ItemId,
                payload = document.RootElement.Clone(),
            });
        }

        return JsonSerializer.Serialize(
                   new
                   {
                       schema_version = "1.0",
                       generated_at = now,
                       events,
                   },
                   new JsonSerializerOptions { WriteIndented = true })
               + Environment.NewLine;
    }

    private async Task<MobileSnapshot> BuildMobileSnapshotAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = ItemSelect + " WHERE archived=0 AND status<>'已闭环' ORDER BY created_at DESC, id DESC";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var cards = new StringBuilder();
        var seeds = new List<SnapshotSeed>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadSiteItem(reader);
            seeds.Add(new SnapshotSeed(item.Id, item.Status));
            var (completedSteps, totalSteps) = GetSnapshotStepProgress(item.NextSteps);
            cards.Append("<article class=\"card\"><header><span class=\"type\">")
                .Append(System.Net.WebUtility.HtmlEncode(item.ItemType))
                .Append("</span><span class=\"status\">")
                .Append(System.Net.WebUtility.HtmlEncode(item.Status))
                .Append("</span></header><p class=\"text\">")
                .Append(System.Net.WebUtility.HtmlEncode(item.Text))
                .Append("</p><dl>");
            AppendSnapshotField(cards, "区域", item.SiteArea);
            AppendSnapshotField(cards, "关联节点", item.LinkedNode);
            AppendSnapshotField(cards, "优先级", item.Priority);
            AppendSnapshotField(cards, "分类", item.Category);
            AppendSnapshotField(cards, "到期", item.DueAt);
            AppendSnapshotField(cards, "提醒", item.RemindAt);
            AppendSnapshotField(cards, "计划日期", item.PlannedDate);
            if (totalSteps > 0)
            {
                AppendSnapshotField(cards, "下一步进度", $"{completedSteps}/{totalSteps}");
            }
            else
            {
                AppendSnapshotField(cards, "下一步", item.NextAction);
            }

            cards.Append("</dl></article>");
        }

        const string styles = """
            <style>
              :root { color-scheme: light; font-family: -apple-system, BlinkMacSystemFont, \"Segoe UI\", sans-serif; }
              body { margin: 0; background: #f4f6f8; color: #17212b; }
              main { max-width: 760px; margin: 0 auto; padding: 20px 14px 32px; }
              h1 { margin: 0 0 16px; font-size: 22px; }
              .card { margin: 10px 0; padding: 14px; border-radius: 12px; background: #fff; box-shadow: 0 1px 4px #1d2a3a18; }
              header { display: flex; gap: 8px; align-items: center; color: #536170; font-size: 13px; }
              .type, .status { padding: 2px 7px; border-radius: 999px; background: #edf3f8; }
              .status { background: #fff4db; color: #8a5b00; }
              .text { margin: 10px 0; font-size: 16px; line-height: 1.55; white-space: pre-wrap; }
              dl { display: grid; grid-template-columns: auto 1fr; gap: 5px 10px; margin: 0; font-size: 13px; }
              dt { color: #6b7785; } dd { margin: 0; overflow-wrap: anywhere; }
            </style>
            """;
        return new MobileSnapshot(
            $"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>手机快照</title>{styles}</head><body><main><h1>工地事项快照</h1>{cards}</main></body></html>",
            seeds);
    }

    /// <summary>
    /// CR-063 T1 option 3：快照上传成功后，为「手机已被展示过、但基线仍为空」的条目播种基线。
    /// 守卫 sj_last_status='' 与 item_type<>'note' 与既有 :461/:815 守卫一致；
    /// 不写审计、不碰 collector —— 与 RecordPhoneLastStatusAsync 的记账口径相同。
    /// </summary>
    private async Task SeedPhoneLastStatusFromSnapshotAsync(
        IReadOnlyList<SnapshotSeed> seeds,
        CancellationToken cancellationToken)
    {
        if (seeds.Count == 0)
        {
            return;
        }

        await ExecuteWriteAsync(async (connection, transaction, _, token) =>
        {
            foreach (var seed in seeds)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE items
                    SET sj_last_status=$status
                    WHERE id=$id AND sj_last_status='' AND item_type<>'note'
                    """;
                command.Parameters.AddWithValue("$status", seed.Status);
                command.Parameters.AddWithValue("$id", seed.Id);
                await command.ExecuteNonQueryAsync(token);
            }

            return 0;
        }, cancellationToken);
    }

    private static void AppendSnapshotField(StringBuilder cards, string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        cards.Append("<dt>")
            .Append(System.Net.WebUtility.HtmlEncode(label))
            .Append("</dt><dd>")
            .Append(System.Net.WebUtility.HtmlEncode(value))
            .Append("</dd>");
    }

    private static (int Completed, int Total) GetSnapshotStepProgress(string nextSteps)
    {
        using var document = JsonDocument.Parse(nextSteps);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("next_steps 必须为 JSON 数组。");
        }

        var completed = 0;
        var total = 0;
        foreach (var step in document.RootElement.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object
                || !step.TryGetProperty("done", out var done)
                || done.ValueKind != JsonValueKind.Number
                || !done.TryGetInt32(out var value)
                || value is not 0 and not 1)
            {
                throw new InvalidOperationException("next_steps 数据无效。");
            }

            total++;
            completed += value;
        }

        return (completed, total);
    }

    private async Task<int> PruneDeliveredOutboxAsync(string now, CancellationToken cancellationToken)
    {
        var cutoff = ParseMoment(now)?.AddDays(-30)
            ?? throw new InvalidOperationException("当前时间无效。");
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            await using var select = connection.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT id, at, event, item_id FROM sync_outbox WHERE delivered=1 ORDER BY id";
            await using var reader = await select.ExecuteReaderAsync(token);
            var rows = new List<(long Id, string At, string Event, string ItemId)>();
            while (await reader.ReadAsync(token))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }

            var removed = 0;
            foreach (var row in rows)
            {
                var eventAt = ParseMoment(row.At);
                if (eventAt is null || eventAt >= cutoff)
                {
                    continue;
                }

                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM sync_outbox WHERE id=$id";
                delete.Parameters.AddWithValue("$id", row.Id);
                if (await delete.ExecuteNonQueryAsync(token) != 1)
                {
                    continue;
                }

                await InsertEditLogAsync(
                    connection,
                    transaction,
                    now,
                    "win-sync",
                    "sync_outbox",
                    row.ItemId,
                    "*",
                    "delete",
                    JsonSerializer.Serialize(new { id = row.Id, @event = row.Event }),
                    "",
                    token);
                removed++;
            }

            return removed;
        }, cancellationToken);
    }

    private static string DailyHashKey(string dateText, bool extractItems) =>
        $"ingest:daily:{dateText}:{(extractItems ? "extract" : "index")}:hash";

    private async Task<bool> IsDailyHashCurrentAsync(
        string dateText,
        string hash,
        bool extractItems,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", DailyHashKey(dateText, extractItems));
        var current = await command.ExecuteScalarAsync(cancellationToken);
        return string.Equals(current as string, hash, StringComparison.Ordinal);
    }

    private async Task<ApplyOutcome> IndexDailyDocumentAsync(
        DailyDocument document,
        string hash,
        CancellationToken cancellationToken)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var at = Now();
            await UpsertDailyLogAsync(connection, transaction, collector, document, at, token);
            await SetMetaAsync(
                connection,
                transaction,
                DailyHashKey(document.Date, extractItems: false),
                hash,
                at,
                token);
            return new ApplyOutcome();
        }, cancellationToken);
    }

    private async Task<ApplyOutcome> ApplyDailyDocumentAsync(
        DailyDocument document,
        string hash,
        IngestAccumulator accumulator,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var at = Now();
            await UpsertDailyLogAsync(connection, transaction, collector, document, at, token);
            return new ApplyOutcome();
        }, cancellationToken);

        var allEntriesSucceeded = true;
        foreach (var entry in document.Entries)
        {
            if (entry.FailureReason is not null)
            {
                allEntriesSucceeded = false;
                await RecordFailureAsync(
                    entry.StableKey,
                    entry.FailureReason,
                    "daily_items",
                    "win-ingest",
                    accumulator,
                    cancellationToken);
                continue;
            }

            try
            {
                outcome += await ApplyDailyEntryAsync(entry, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                allEntriesSucceeded = false;
                await RecordFailureAsync(
                    entry.StableKey,
                    "日报事项格式或写入无效。",
                    "daily_items",
                    "win-ingest",
                    accumulator,
                    cancellationToken);
            }
        }

        // Only a wholly successful document may advance the root hash. A malformed entry
        // therefore remains eligible for retry while already successful entries are skipped
        // by their individual content hashes.
        if (allEntriesSucceeded)
        {
            await SetDailyHashAsync(document.Date, hash, extractItems: true, cancellationToken);
        }

        return outcome;
    }

    private async Task<ApplyOutcome> ApplyDailyEntryAsync(
        DailySourceEntry entry,
        CancellationToken cancellationToken)
    {
        var item = entry.Item
            ?? throw new ArgumentException("日报事项格式无效。", nameof(entry));
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var at = Now();
            var previousHash = await ReadMetaAsync(connection, transaction, $"ingest:hash:{entry.StableKey}", token);
            var mappedId = await ReadMetaAsync(connection, transaction, $"migration:item:{entry.StableKey}", token);
            var existing = string.IsNullOrWhiteSpace(mappedId)
                ? await ReadItemByReferenceAsync(connection, transaction, item.ItemId, token)
                : await ReadItemByReferenceAsync(connection, transaction, mappedId, token);

            if (existing is null && entry.Kind is "closure" or "tracking")
            {
                existing = await FindBestDailyMatchAsync(
                    connection,
                    transaction,
                    item.Text,
                    entry.Kind == "closure" ? ["issue"] : ["issue", "task"],
                    token);
            }

            if (existing is not null && string.Equals(previousHash, entry.ContentHash, StringComparison.Ordinal))
            {
                return new ApplyOutcome(Skipped: 1);
            }

            ApplyOutcome outcome;
            if (existing is null)
            {
                await InsertSourceItemAsync(connection, transaction, collector, item, "win-ingest", at, token);
                outcome = new ApplyOutcome(1, 0, 1, item.Status == "已闭环" ? 1 : 0, 0);
                existing = await ReadItemByReferenceAsync(connection, transaction, item.ItemId, token)
                    ?? throw new InvalidOperationException("日报事项创建后无法读取。");
            }
            else if (entry.Kind == "tracking")
            {
                outcome = await AppendDailyTrackingAsync(connection, transaction, collector, existing, entry, item, at, token);
            }
            else if (entry.Kind == "closure")
            {
                var closureItem = item with
                {
                    Text = existing.Text,
                    HasPhotos = false,
                    Photos = null,
                    Category = null,
                    Status = "已闭环",
                };
                outcome = await ApplySourceUpdateAsync(
                    connection,
                    transaction,
                    collector,
                    existing,
                    closureItem,
                    "win-ingest",
                    at,
                    token,
                    isPhoneUplink: false);
            }
            else
            {
                outcome = await ApplySourceUpdateAsync(
                    connection,
                    transaction,
                    collector,
                    existing,
                    item,
                    "win-ingest",
                    at,
                    token,
                    isPhoneUplink: false);
            }

            await SetMetaAsync(connection, transaction, $"migration:item:{entry.StableKey}", existing.Id, at, token);
            await SetMetaAsync(connection, transaction, $"ingest:hash:{entry.StableKey}", entry.ContentHash, at, token);
            return outcome;
        }, cancellationToken);
    }

    private static async Task<ApplyOutcome> AppendDailyTrackingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        SiteItem existing,
        DailySourceEntry entry,
        UplinkItem item,
        string at,
        CancellationToken cancellationToken)
    {
        var content = $"仍需跟踪：{item.Text} [ingest-key:{entry.StableKey}]";
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT EXISTS(SELECT 1 FROM timeline WHERE item_id=$itemId AND action='note' AND content=$content)";
        exists.Parameters.AddWithValue("$itemId", existing.Id);
        exists.Parameters.AddWithValue("$content", content);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
        {
            return new ApplyOutcome(Skipped: 1);
        }

        var values = ToValues(existing);
        values["updated_at"] = at;
        values["sync_rev"] = existing.SyncRev + 1;
        await UpdateItemAsync(connection, transaction, existing.Id, values, ["updated_at", "sync_rev"], cancellationToken);
        await InsertTimelineAsync(connection, transaction, collector, existing.Id, item.CreatedAt, "note", content, cancellationToken);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "win-ingest",
            "timeline",
            existing.Id,
            "content",
            "create",
            "",
            content,
            cancellationToken);
        return new ApplyOutcome(Updated: 1, TimelineAppended: 1);
    }

    private static async Task<SiteItem?> FindBestDailyMatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string text,
        IReadOnlyList<string> itemTypes,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ItemSelect + $" WHERE item_type IN ({string.Join(", ", itemTypes.Select((_, index) => "$type" + index))}) ORDER BY created_at DESC";
        for (var index = 0; index < itemTypes.Count; index++)
        {
            command.Parameters.AddWithValue("$type" + index, itemTypes[index]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        SiteItem? best = null;
        var bestScore = 0d;
        while (await reader.ReadAsync(cancellationToken))
        {
            var candidate = ReadSiteItem(reader);
            var score = DailySimilarity(text, candidate.Text);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return bestScore >= 0.38d ? best : null;
    }

    private static double DailySimilarity(string left, string right)
    {
        var normalizedLeft = string.Concat(left.Where(character => !char.IsWhiteSpace(character)));
        var normalizedRight = string.Concat(right.Where(character => !char.IsWhiteSpace(character)));
        if (string.IsNullOrWhiteSpace(normalizedLeft) || string.IsNullOrWhiteSpace(normalizedRight))
        {
            return 0;
        }

        if (normalizedLeft.Contains(normalizedRight, StringComparison.Ordinal)
            || normalizedRight.Contains(normalizedLeft, StringComparison.Ordinal))
        {
            return 1;
        }

        var leftSet = normalizedLeft.ToHashSet();
        var rightSet = normalizedRight.ToHashSet();
        var shared = leftSet.Count(character => rightSet.Contains(character));
        return (2d * shared) / (leftSet.Count + rightSet.Count);
    }

    private static async Task<string> ReadMetaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? "";
    }

    private async Task UpsertDailyLogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        DailyDocument document,
        string at,
        CancellationToken cancellationToken)
    {
        await using var existsCommand = connection.CreateCommand();
        existsCommand.Transaction = transaction;
        existsCommand.CommandText = "SELECT front, sections, src_mtime FROM daily_logs WHERE date=$date";
        existsCommand.Parameters.AddWithValue("$date", document.Date);
        await using var existsReader = await existsCommand.ExecuteReaderAsync(cancellationToken);
        var existed = await existsReader.ReadAsync(cancellationToken);
        var oldFront = existed ? existsReader.GetString(0) : "";
        var oldSections = existed ? existsReader.GetString(1) : "";
        var oldModifiedTime = existed
            ? Convert.ToDouble(existsReader.GetValue(2), CultureInfo.InvariantCulture)
            : 0d;
        await existsReader.DisposeAsync();

        if (existed
            && string.Equals(oldFront, document.FrontJson, StringComparison.Ordinal)
            && string.Equals(oldSections, document.SectionsJson, StringComparison.Ordinal)
            && oldModifiedTime.Equals(document.SourceModifiedTime))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO daily_logs(date, front, sections, src_mtime, imported_at)
            VALUES($date, $front, $sections, $mtime, $at)
            ON CONFLICT(date) DO UPDATE SET
              front=excluded.front,
              sections=excluded.sections,
              src_mtime=excluded.src_mtime,
              imported_at=excluded.imported_at
            """;
        command.Parameters.AddWithValue("$date", document.Date);
        command.Parameters.AddWithValue("$front", document.FrontJson);
        command.Parameters.AddWithValue("$sections", document.SectionsJson);
        command.Parameters.AddWithValue("$mtime", document.SourceModifiedTime);
        command.Parameters.AddWithValue("$at", at);
        await command.ExecuteNonQueryAsync(cancellationToken);
        // CR-031：日报行只记录实际变化的冻结字段（front/sections 是 JSON 文本列，解析后落盘）。
        if (!existed)
        {
            collector.AddRegister(
                "daily_logs",
                document.Date,
                "$entity",
                "set",
                JsonSerializer.SerializeToElement(new { state = "active" }),
                at);
        }

        if (!existed
            || !string.Equals(oldFront, document.FrontJson, StringComparison.Ordinal))
        {
            collector.AddRegister(
                "daily_logs",
                document.Date,
                "front",
                "set",
                ReplicationSurface.ValueElement("daily_logs", "front", document.FrontJson),
                at);
        }

        if (!existed
            || !string.Equals(oldSections, document.SectionsJson, StringComparison.Ordinal))
        {
            collector.AddRegister(
                "daily_logs",
                document.Date,
                "sections",
                "set",
                ReplicationSurface.ValueElement("daily_logs", "sections", document.SectionsJson),
                at);
        }

        if (!existed || !oldModifiedTime.Equals(document.SourceModifiedTime))
        {
            collector.AddRegister(
                "daily_logs",
                document.Date,
                "src_mtime",
                "set",
                ReplicationSurface.ValueElement("daily_logs", "src_mtime", document.SourceModifiedTime),
                at);
        }

        collector.AddRegister(
            "daily_logs",
            document.Date,
            "imported_at",
            "set",
            ReplicationSurface.ValueElement("daily_logs", "imported_at", at),
            at);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "win-ingest",
            "daily_logs",
            document.Date,
            "*",
            existed ? "update" : "create",
            existed ? JsonSerializer.Serialize(new { front = oldFront, sections = oldSections }) : "",
            JsonSerializer.Serialize(new { document.FrontJson, document.SectionsJson }),
            cancellationToken);
    }

    private async Task SetDailyHashAsync(
        string dateText,
        string hash,
        bool extractItems,
        CancellationToken cancellationToken)
    {
        await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            await SetMetaAsync(
                connection,
                transaction,
                DailyHashKey(dateText, extractItems),
                hash,
                Now(),
                token);
            return 0;
        }, cancellationToken);
    }

    private async Task SetMetaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value,
        string at,
        CancellationToken cancellationToken)
    {
        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT v FROM meta WHERE k=$key";
        read.Parameters.AddWithValue("$key", key);
        var old = await read.ExecuteScalarAsync(cancellationToken) as string ?? "";
        if (string.Equals(old, value, StringComparison.Ordinal))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO meta(k, v) VALUES($key, $value)
            ON CONFLICT(k) DO UPDATE SET v=excluded.v
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await InsertEditLogAsync(
            connection,
            transaction,
            at,
            "win-ingest",
            "meta",
            key,
            "v",
            string.IsNullOrEmpty(old) ? "create" : "update",
            old,
            value,
            cancellationToken);
    }

    private static DailyDocument ParseDailyDocument(byte[] content, string dateText, DateTimeOffset? modifiedAt)
    {
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetString(content)
            .TrimStart('\uFEFF');
        var (front, body) = ParseFrontMatter(text);
        var sections = ParseDailySections(body);
        var createdAt = NormalizeDateTime(front.TryGetValue("generated_at", out var generatedAt) ? generatedAt : dateText);
        var entries = new List<DailySourceEntry>();

        if (sections.TryGetValue("现场记录", out var records))
        {
            for (var index = 0; index < records.Items.Count; index++)
            {
                var record = records.Items[index];
                var itemType = record.Title.Contains("现场问题", StringComparison.Ordinal) ? "issue"
                    : record.Title.Contains("工作事项", StringComparison.Ordinal) ? "task"
                    : "note";
                var stableKey = $"daily|{dateText}|现场记录|{index + 1}";
                var itemId = DeterministicId(createdAt, stableKey);
                var itemText = JoinDailyOriginalText(record.Title, record.Text);
                var status = DailyStatus(record.Title, itemType);
                var category = itemType == "issue" ? InferCategory(itemText) : null;
                entries.Add(CreateDailySourceEntry("record", stableKey, () =>
                {
                    var item = new UplinkItem(
                        itemId,
                        itemType,
                        itemText,
                        NormalizePhotoList(record.Photos, dateText),
                        true,
                        category,
                        Array.Empty<string>(),
                        false,
                        status,
                        null,
                        null,
                        null,
                        null,
                        createdAt,
                        createdAt,
                        status == "已闭环" ? (string.IsNullOrWhiteSpace(record.Text) ? "日报记载已闭环" : record.Text.Trim()) : "",
                        status == "已闭环" ? createdAt : "");
                    return item;
                }));
            }
        }

        if (sections.TryGetValue("问题闭环", out var closures))
        {
            for (var index = 0; index < closures.Items.Count; index++)
            {
                var record = closures.Items[index];
                var (title, result) = SplitDailyClosure(record.Title);
                var stableKey = $"daily|{dateText}|问题闭环|{index + 1}";
                var itemId = DeterministicId(createdAt, stableKey);
                entries.Add(CreateDailySourceEntry("closure", stableKey, () =>
                {
                    var item = new UplinkItem(
                        itemId,
                        "issue",
                        title,
                        Array.Empty<string>(),
                        true,
                        InferCategory(title),
                        NormalizePhotoList(record.Photos, dateText),
                        true,
                        "已闭环",
                        null,
                        null,
                        null,
                        null,
                        createdAt,
                        createdAt,
                        string.IsNullOrWhiteSpace(result) ? "日报记载已闭环" : result,
                        createdAt);
                    return item;
                }));
            }
        }

        if (sections.TryGetValue("仍需跟踪", out var tracking))
        {
            for (var index = 0; index < tracking.Items.Count; index++)
            {
                var record = tracking.Items[index];
                var stableKey = $"daily|{dateText}|仍需跟踪|{index + 1}";
                var item = new UplinkItem(
                    DeterministicId(createdAt, stableKey),
                    "task",
                    record.Title.Trim(),
                    Array.Empty<string>(),
                    true,
                    null,
                    Array.Empty<string>(),
                    false,
                    "跟进中",
                    null,
                    null,
                    null,
                    null,
                    createdAt,
                    createdAt,
                    "",
                    "");
                entries.Add(new DailySourceEntry("tracking", stableKey, item, DailyContentHash("tracking", item)));
            }
        }

        var sectionsJson = JsonSerializer.Serialize(sections.ToDictionary(
            pair => pair.Key,
            pair => new { raw = pair.Value.Raw, items = pair.Value.Items }));
        return new DailyDocument(
            dateText,
            JsonSerializer.Serialize(front),
            sectionsJson,
            modifiedAt?.ToUnixTimeSeconds() ?? 0,
            entries);
    }

    private static (Dictionary<string, string> Front, string Body) ParseFrontMatter(string text)
    {
        var front = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!text.StartsWith("---", StringComparison.Ordinal))
        {
            return (front, text);
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var end = Array.FindIndex(lines, 1, line => string.Equals(line.Trim(), "---", StringComparison.Ordinal));
        if (end < 0)
        {
            throw new ArgumentException("日报 front matter 缺少结束分隔线。");
        }

        for (var index = 1; index < end; index++)
        {
            var separator = lines[index].IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            front[lines[index][..separator].Trim()] = lines[index][(separator + 1)..].Trim().Trim('"');
        }

        return (front, string.Join("\n", lines[(end + 1)..]));
    }

    private static Dictionary<string, DailySection> ParseDailySections(string body)
    {
        var sections = new Dictionary<string, DailySection>(StringComparer.Ordinal);
        var current = "__lead__";
        var buffer = new List<string>();
        void Flush()
        {
            var raw = string.Join("\n", buffer.Where(line => !line.TrimStart().StartsWith("# ", StringComparison.Ordinal))).Trim();
            if (current == "__lead__" && string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var parsed = new List<DailyEntry>();
            var chunks = Regex.Split(raw, "(?m)^###\\s+");
            if (chunks.Length > 1)
            {
                foreach (var chunk in chunks.Skip(1))
                {
                    var lines = chunk.Trim().Split('\n');
                    var title = lines.Length == 0 ? "" : lines[0].Trim();
                    var content = string.Join("\n", lines.Skip(1)).Trim();
                    parsed.Add(new DailyEntry(title, content, ExtractImages(chunk)));
                }
            }
            else
            {
                foreach (var line in raw.Split('\n'))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                    {
                        var value = trimmed[2..].Trim();
                        parsed.Add(new DailyEntry(value, "", ExtractImages(value)));
                    }
                }
            }

            sections[current] = new DailySection(raw, parsed);
        }

        foreach (var line in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var match = Regex.Match(line, "^##\\s+(.+)$");
            if (match.Success)
            {
                Flush();
                current = match.Groups[1].Value.Trim();
                buffer.Clear();
            }
            else
            {
                buffer.Add(line);
            }
        }

        Flush();
        return sections;
    }

    private static IReadOnlyList<string> ExtractImages(string text) => Regex.Matches(
            text,
            @"!\[[^\]]*\]\((?:<([^>]+)>|([^\)]+))\)")
        .Select(match => !string.IsNullOrWhiteSpace(match.Groups[1].Value)
            ? match.Groups[1].Value
            : match.Groups[2].Value)
        .ToArray();

    private static IReadOnlyList<string> NormalizePhotoList(IEnumerable<string> photos, string? dateText) =>
        photos.Select(photo => NormalizePhotoPath(photo, dateText)).ToArray();

    private static string NormalizePhotoPath(string raw, string? dateText)
    {
        var value = raw.Trim();
        if (value.StartsWith('<') && value.EndsWith('>'))
        {
            value = value[1..^1].Trim();
        }

        value = value.Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        if (string.IsNullOrWhiteSpace(value)
            || value.StartsWith("/", StringComparison.Ordinal)
            || Regex.IsMatch(value, "^[a-zA-Z]:")
            || Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            throw new ArgumentException("照片必须使用安全相对路径。");
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("照片必须使用安全相对路径。");
        }

        var normalized = string.Join('/', segments);
        return !string.IsNullOrWhiteSpace(dateText) && segments[0] == "原图"
            ? $"{dateText}/{normalized}"
            : normalized;
    }

    private static IReadOnlyList<string>? TryReadPhotoArray(
        JsonElement value,
        string field,
        string? dateText,
        out bool exists)
    {
        exists = value.TryGetProperty(field, out var array);
        if (!exists)
        {
            return null;
        }

        if (array.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (array.ValueKind != JsonValueKind.Array || array.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.String))
        {
            throw new ArgumentException($"{field} 必须为文本数组。");
        }

        return array.EnumerateArray().Select(entry => NormalizePhotoPath(entry.GetString() ?? "", dateText)).ToArray();
    }

    private static string? ReadTimestampField(JsonElement value, string field)
    {
        if (!value.TryGetProperty(field, out var raw))
        {
            return null;
        }

        var text = GetString(raw).Trim();
        return string.IsNullOrWhiteSpace(text) ? "" : NormalizeDateTime(text);
    }

    private static string? MapItemType(string sourceType) => sourceType.Trim().ToUpperInvariant() switch
    {
        "SITE_ISSUE" => "issue",
        "SITE_FACT" => "note",
        "WORK_TASK" => "task",
        "WORK_NOTE" => "note",
        "DAILY_REMINDER" => null,
        "ISSUE" => "issue",
        "TASK" => "task",
        "NOTE" => "note",
        _ => throw new ArgumentException("上行 item_type 无效。"),
    };

    private static string MapStatus(string status) => status.Trim().ToUpperInvariant() switch
    {
        "OPEN" or "未处理" => "未处理",
        "FOLLOW_UP" or "IN_PROGRESS" or "WAITING" or "跟进中" => "跟进中",
        "DONE" or "CANCELLED" or "已闭环" => "已闭环",
        _ => throw new ArgumentException("上行 status 无效。"),
    };

    private static string GetRequiredString(JsonElement value, string property)
    {
        var text = ReadOptionalString(value, property);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException($"缺少 {property}。");
        }

        return text;
    }

    private static string ReadOptionalString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var raw) ? GetString(raw).Trim() : "";

    private static string GetString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null => "",
        _ => throw new ArgumentException("字段必须为文本。"),
    };

    private static string EntryId(JsonElement value, string stream, int index) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString())
            ? id.GetString()!
            : $"{stream}[{index}]";

    private static string EffectiveStamp(string? incomingStamp, string generatedAt) =>
        string.IsNullOrWhiteSpace(incomingStamp)
            ? NormalizeDateTime(generatedAt)
            : NormalizeDateTime(incomingStamp);

    private static string NormalizeDateTime(string value, string fallback = "")
    {
        var raw = string.IsNullOrWhiteSpace(value) ? fallback.Trim() : value.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("时间不能为空。");
        }

        if (Regex.IsMatch(raw, "^\\d{4}-\\d{2}-\\d{2}$"))
        {
            raw += "T00:00:00+08:00";
        }
        else
        {
            var firstSpace = raw.IndexOf(' ');
            if (firstSpace >= 0)
            {
                raw = raw[..firstSpace] + "T" + raw[(firstSpace + 1)..];
            }
            if (raw.EndsWith('Z'))
            {
                raw = raw[..^1] + "+00:00";
            }
        }

        var hasExplicitOffset = Regex.IsMatch(raw, @"(?:Z|[+-]\d{2}:\d{2})$");
        DateTimeOffset parsed;
        if (hasExplicitOffset)
        {
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
            {
                throw new ArgumentException("时间不是合法 ISO8601。");
            }
        }
        else if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var local))
        {
            parsed = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromHours(8));
        }
        else
        {
            throw new ArgumentException("时间不是合法 ISO8601。");
        }

        return parsed.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset? ParseMoment(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            ? parsed
            : null;

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string DeterministicId(string createdAt, string stableKey)
    {
        var instant = ParseMoment(createdAt) ?? throw new ArgumentException("日报创建时间无效。");
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableKey))).ToLowerInvariant()[..5];
        return $"sj-{instant.ToUnixTimeMilliseconds()}-{suffix}";
    }

    private static string DailyContentHash(string kind, UplinkItem item) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { kind, item }))));

    private static DailySourceEntry CreateDailySourceEntry(
        string kind,
        string stableKey,
        Func<UplinkItem> createItem)
    {
        try
        {
            var item = createItem();
            return new DailySourceEntry(kind, stableKey, item, DailyContentHash(kind, item), null);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            // A malformed image/path belongs to this one parsed entry, not to the entire日报.
            return new DailySourceEntry(kind, stableKey, null, "", "日报事项格式无效。");
        }
    }

    private static string JoinDailyOriginalText(string title, string body)
    {
        var cleanTitle = Regex.Replace(title, @"[（(](?:现场问题|工作事项|随手记)[^）)]*[）)]", "").Trim();
        cleanTitle = string.IsNullOrWhiteSpace(cleanTitle) ? title.Trim() : cleanTitle;
        var content = body.Trim();
        return string.IsNullOrWhiteSpace(content) || content == cleanTitle || content.StartsWith(cleanTitle + "\n", StringComparison.Ordinal)
            ? cleanTitle
            : $"{cleanTitle}\n{content}";
    }

    private static string DailyStatus(string title, string itemType)
    {
        if (itemType == "note")
        {
            return "";
        }

        if (title.Contains("已闭环", StringComparison.Ordinal) || title.Contains("已完成", StringComparison.Ordinal))
        {
            return "已闭环";
        }

        return title.Contains("待复查", StringComparison.Ordinal)
            || title.Contains("进行中", StringComparison.Ordinal)
            || title.Contains("整改中", StringComparison.Ordinal)
            || title.Contains("跟进中", StringComparison.Ordinal)
            ? "跟进中"
            : "未处理";
    }

    private static string InferCategory(string text)
    {
        var categories = new (string Name, string[] Keys)[]
        {
            ("安全", ["安全", "防护", "触电", "坠落", "通道", "度汛", "汛期"]),
            ("质量", ["质量", "钢筋", "混凝土", "焊缝", "裂缝", "渗水", "封堵", "模板"]),
            ("进度", ["进度", "工期", "滞后", "开工", "完成节点"]),
            ("协调", ["协调", "审批", "对接", "沟通", "交办"]),
        };
        return categories.FirstOrDefault(pair => pair.Keys.Any(text.Contains)).Name ?? "安全";
    }

    private static (string Title, string Result) SplitDailyClosure(string raw)
    {
        foreach (var marker in new[] { "——", "—", "－" })
        {
            var index = raw.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0)
            {
                return (raw[..index].Trim(), raw[(index + marker.Length)..].Trim());
            }
        }

        var match = Regex.Match(raw, "\\s+-\\s+");
        return match.Success
            ? (raw[..match.Index].Trim(), raw[(match.Index + match.Length)..].Trim())
            : (raw.Trim(), raw.Trim());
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

    private static async Task<SiteItem?> ReadItemByReferenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string reference,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ItemSelect + " WHERE id=$id OR origin_ref=$id ORDER BY CASE WHEN id=$id THEN 0 ELSE 1 END LIMIT 1";
        command.Parameters.AddWithValue("$id", reference);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSiteItem(reader) : null;
    }

    private static async Task<bool> HasTimelineTextAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        string content,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM timeline WHERE item_id=$itemId AND action='append_text' AND content=$content)";
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$content", content);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyDictionary<string, object> values,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO items({string.Join(", ", ItemColumns)}) VALUES({string.Join(", ", ItemColumns.Select(column => "$" + column))})";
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
        var ordered = ItemColumns
            .Where(column => column != "id" && fields.Contains(column, StringComparer.Ordinal))
            .ToArray();
        if (ordered.Length == 0)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE items SET {string.Join(", ", ordered.Select(field => $"{field}=${field}"))} WHERE id=$id";
        foreach (var field in ordered)
        {
            command.Parameters.AddWithValue("$" + field, values[field]);
        }

        command.Parameters.AddWithValue("$id", itemId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("事项写入失败。");
        }
    }

    private static async Task InsertTimelineAsync(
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
        var eventId = collector.AddTimelineAppend(itemId, at, "sj", action, content, at);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO timeline(item_id, at, by_end, action, content, event_id)
            VALUES($itemId, $at, 'sj', $action, $content, $eventId)
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$eventId", eventId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEditLogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string at,
        string source,
        string table,
        string itemId,
        string field,
        string operation,
        string oldValue,
        string newValue,
        CancellationToken cancellationToken,
        string result = "success")
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result, batch_id)
            VALUES($at, $source, $table, $itemId, $field, $operation, $oldValue, $newValue, $result, $batchId)
            """;
        command.Parameters.AddWithValue("$at", at);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        command.Parameters.AddWithValue("$result", result);
        command.Parameters.AddWithValue("$batchId", SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task RecordFailureAsync(
        string itemId,
        string reason,
        string stream,
        string source,
        IngestAccumulator accumulator,
        CancellationToken cancellationToken,
        bool countAsFailedItem = true)
    {
        accumulator.Failures.Add(new SyncFailure(stream, itemId, reason));
        if (countAsFailedItem)
        {
            accumulator.FailedItems++;
        }

        await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            await InsertEditLogAsync(
                connection,
                transaction,
                Now(),
                source,
                "items",
                itemId,
                "*",
                "ingest",
                "",
                JsonSerializer.Serialize(new { stream, reason }),
                token,
                result: "failed");
            return 0;
        }, cancellationToken);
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
        NeedsReport = reader.IsDBNull(20) ? 0 : Convert.ToInt32(reader.GetInt64(20), CultureInfo.InvariantCulture),
        Result = GetString(reader, 21),
        ClosedAt = GetString(reader, 22),
        ClosedBy = GetString(reader, 23),
        Category = GetString(reader, 24),
        Severity = GetString(reader, 25),
        RectifyPhotos = GetString(reader, 26),
        BizType = GetString(reader, 27),
        SourceKind = GetString(reader, 28),
        PlannedDate = GetString(reader, 29),
        Archived = reader.IsDBNull(30) ? 0 : Convert.ToInt32(reader.GetInt64(30), CultureInfo.InvariantCulture),
        PromotedTo = GetString(reader, 31),
        PromotedFrom = GetString(reader, 32),
        PendingDecision = reader.IsDBNull(33) ? 0 : Convert.ToInt32(reader.GetInt64(33), CultureInfo.InvariantCulture),
        OriginRef = GetString(reader, 34),
        SyncRev = reader.IsDBNull(35) ? 0 : Convert.ToInt32(reader.GetInt64(35), CultureInfo.InvariantCulture),
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private sealed class IngestAccumulator
    {
        public int DailyLogsImported { get; set; }
        public int Inserted { get; set; }
        public int Updated { get; set; }
        public int TimelineAppended { get; set; }
        public int AutoClosed { get; set; }
        public int Skipped { get; set; }
        public int FailedItems { get; set; }
        public int Acknowledged { get; set; }
        public bool UplinkPresent { get; set; }
        public bool FileFailed { get; set; }
        public List<SyncFailure> Failures { get; } = [];

        public void Add(ApplyOutcome outcome)
        {
            Inserted += outcome.Inserted;
            Updated += outcome.Updated;
            TimelineAppended += outcome.TimelineAppended;
            AutoClosed += outcome.AutoClosed;
            Skipped += outcome.Skipped;
        }

        public IngestResult ToResult() => new()
        {
            DailyLogsImported = DailyLogsImported,
            Inserted = Inserted,
            Updated = Updated,
            TimelineAppended = TimelineAppended,
            AutoClosed = AutoClosed,
            Skipped = Skipped,
            FailedItems = FailedItems,
            Acknowledged = Acknowledged,
            UplinkPresent = UplinkPresent,
            FileFailed = FileFailed,
            Failures = Failures.ToArray(),
        };
    }

    private sealed record UplinkSnapshot(
        string GeneratedAt,
        IReadOnlyList<JsonElement> RawItems,
        IReadOnlyList<JsonElement> RawRecentClosed);

    private sealed record UplinkItem(
        string ItemId,
        string ItemType,
        string Text,
        IReadOnlyList<string>? Photos,
        bool HasPhotos,
        string? Category,
        IReadOnlyList<string>? RectifyPhotos,
        bool HasRectifyPhotos,
        string? Status,
        string? DueAt,
        string? DueUpdatedAt,
        string? RemindAt,
        string? RemindUpdatedAt,
        string CreatedAt,
        string GeneratedAt,
        string Result,
        string ClosedAt);

    private sealed record UplinkClose(string ItemId, string Result, string ClosedAt);

    private sealed record PendingOutboxRow(long Id, string Event, string ItemId, string Payload);

    private sealed record DownlinkEvent(string Event, string ItemId, JsonElement Payload);

    private sealed record DownlinkBundle(string SchemaVersion, string GeneratedAt, IReadOnlyList<DownlinkEvent> Events);

    private sealed record SnapshotSeed(string Id, string Status);

    private sealed record MobileSnapshot(string Html, IReadOnlyList<SnapshotSeed> Seeds);

    private sealed record FieldChange(string Field, string OldValue, string NewValue, string Table, string Operation);

    private readonly record struct ApplyOutcome(
        int Inserted = 0,
        int Updated = 0,
        int TimelineAppended = 0,
        int AutoClosed = 0,
        int Skipped = 0)
    {
        public static ApplyOutcome operator +(ApplyOutcome left, ApplyOutcome right) => new(
            left.Inserted + right.Inserted,
            left.Updated + right.Updated,
            left.TimelineAppended + right.TimelineAppended,
            left.AutoClosed + right.AutoClosed,
            left.Skipped + right.Skipped);
    }

    private sealed record DailyDocument(
        string Date,
        string FrontJson,
        string SectionsJson,
        double SourceModifiedTime,
        IReadOnlyList<DailySourceEntry> Entries);

    private sealed record DailySourceEntry(
        string Kind,
        string StableKey,
        UplinkItem? Item,
        string ContentHash,
        string? FailureReason = null);

    private sealed record DailySection(string Raw, IReadOnlyList<DailyEntry> Items);

    private sealed record DailyEntry(string Title, string Text, IReadOnlyList<string> Photos);
}
