using System.Collections.Concurrent;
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
    private static readonly string ItemSelect = $"SELECT {ItemSurface.SelectClause} FROM items";

    /// <summary>CR-031：设计 31 §5.1 的 items 冻结复制面（单一来源 ItemSurface）。</summary>
    private static readonly IReadOnlySet<string> ReplicatedItemFieldSet = ItemSurface.ReplicatedFields;

    private static readonly HashSet<string> IssueCategories = new(StringComparer.Ordinal)
    {
        "安全", "质量", "进度", "协调",
    };

    private readonly ConcurrentDictionary<string, string> _lastRecordedFailureReason = new(StringComparer.Ordinal);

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

        // A peer that does not advertise the additive extension remains a strict 1.0 peer.
        // Persisting only the declaration (not a remote data snapshot) lets a restarted service
        // make the same safe downlink decision.
        await RecordPeerCapabilitiesAsync(snapshot.Capabilities, cancellationToken);

        // Apply mobile tombstones before any snapshot item. Snapshot absence never means delete,
        // but a declared tombstone must win over an old create/promote replay in this same pass.
        var incomingTombstones = new Dictionary<string, UplinkMobileTombstone>(StringComparer.Ordinal);
        if (snapshot.RawTombstones.Count > 0 && !snapshot.Capabilities.Tombstones)
        {
            foreach (var raw in snapshot.RawTombstones.Select((value, index) => (Value: value, Index: index + 1)))
            {
                await RecordFailureAsync(
                    EntryId(raw.Value, "tombstones", raw.Index),
                    "对端未确认 tombstone 能力，拒绝应用删除扩展。",
                    "tombstones",
                    "win-sync",
                    accumulator,
                    cancellationToken);
            }
        }
        else
        {
            foreach (var raw in snapshot.RawTombstones.Select((value, index) => (Value: value, Index: index + 1)))
            {
                var fallbackId = EntryId(raw.Value, "tombstones", raw.Index);
                try
                {
                    var tombstone = ParseUplinkMobileTombstone(raw.Value);
                    var outcome = await ApplyMobileTombstoneAsync(tombstone, cancellationToken);
                    accumulator.Add(outcome);
                    incomingTombstones[tombstone.ItemId] = tombstone;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
                {
                    await RecordFailureAsync(
                        fallbackId,
                        $"上行删除墓碑格式或写入失败：{exception.Message}",
                        "tombstones",
                        "win-sync",
                        accumulator,
                        cancellationToken);
                }
            }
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

        var parsedItems = new List<ParsedUplinkItem>();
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

                parsedItems.Add(new ParsedUplinkItem(fallbackId, item));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
            {
                await RecordFailureAsync(
                    fallbackId,
                    $"上行事项格式、写入或生命周期冲突：{exception.Message}",
                    "items",
                    "win-ingest",
                    accumulator,
                    cancellationToken);
            }
        }

        // Android local promotion is a two-record invariant. Parse and validate the full
        // relation set before either side writes; valid pairs are then applied in one SQLite
        // transaction. A standalone archive remains an archive, never a tombstone/delete.
        var promotionPlan = PlanIncomingPromotionRelations(parsedItems);
        foreach (var failed in promotionPlan.FailuresByItemId)
        {
            var fallbackId = parsedItems.FirstOrDefault(entry => entry.Item.ItemId == failed.Key)?.FailureId ?? failed.Key;
            await RecordFailureAsync(
                fallbackId,
                $"上行升格关系无效：{failed.Value}",
                "items",
                "win-sync",
                accumulator,
                cancellationToken);
        }

        var incoming = new Dictionary<string, UplinkItem>(StringComparer.Ordinal);
        var appliedPromotionItems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parsed in parsedItems)
        {
            var item = parsed.Item;
            if (promotionPlan.FailuresByItemId.ContainsKey(item.ItemId))
            {
                continue;
            }

            if (promotionPlan.PairsByItemId.TryGetValue(item.ItemId, out var pair))
            {
                if (!appliedPromotionItems.Add(pair.Source.ItemId))
                {
                    continue;
                }

                appliedPromotionItems.Add(pair.Target.ItemId);
                try
                {
                    var outcome = await ApplyPromotionPairAsync(
                        pair,
                        "win-ingest",
                        cancellationToken,
                        snapshot.Capabilities,
                        closesById);
                    accumulator.Add(outcome);
                    incoming[pair.Source.ItemId] = pair.Source;
                    incoming[pair.Target.ItemId] = pair.Target;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
                {
                    // The pair write has rolled back before diagnostics are recorded, so neither
                    // half of an invalid promotion can leak into the shared item table.
                    await RecordFailureAsync(
                        pair.Source.ItemId,
                        $"上行升格关系写入失败：{exception.Message}",
                        "items",
                        "win-sync",
                        accumulator,
                        cancellationToken);
                    await RecordFailureAsync(
                        pair.Target.ItemId,
                        $"上行升格关系写入失败：{exception.Message}",
                        "items",
                        "win-sync",
                        accumulator,
                        cancellationToken);
                }

                continue;
            }

            try
            {
                var outcome = await ApplySourceItemAsync(
                    CaptureSnapshotStatusForSeparateClose(item, closesById),
                    "win-ingest",
                    cancellationToken,
                    isPhoneUplink: true,
                    snapshot.Capabilities);
                accumulator.Add(outcome);
                incoming[item.ItemId] = item;
                _lastRecordedFailureReason.TryRemove("items|" + parsed.FailureId, out _);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
            {
                await RecordFailureAsync(
                    parsed.FailureId,
                    $"上行事项格式、写入或生命周期冲突：{exception.Message}",
                    "items",
                    "win-sync",
                    accumulator,
                    cancellationToken);
            }
        }

        var successfulCloses = new Dictionary<string, UplinkClose>(StringComparer.Ordinal);
        foreach (var close in closesById.Values)
        {
            try
            {
                var outcome = await ApplyClosureAsync(close, cancellationToken);
                accumulator.Add(outcome);
                successfulCloses[close.ItemId] = close;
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
                successfulCloses,
                incomingTombstones,
                snapshot.Capabilities,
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
        var peerCapabilities = await ReadPeerCapabilitiesAsync(cancellationToken);
        var downlink = BuildDownlink(pending, now, peerCapabilities);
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
                    Encoding.UTF8.GetBytes(downlink.Content),
                    "application/json; charset=utf-8",
                    cancellationToken);
                downlinkSucceeded = downlink.Deferred.Count == 0;
                if (downlink.Deferred.Count > 0)
                {
                    errors.AddRange(downlink.Deferred);
                }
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

        var pruned = await PruneDeliveredOutboxAsync(now, cancellationToken);
        return new ExportResult
        {
            EventsPackaged = downlink.EventCount,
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
        // O3：v1 上行与 v2 同硬上限 —— 文件 16 MiB、条目 10 000、嵌套深度 64；超限大声失败。
        if (content.Length > ReplicationV2Limits.MaxSegmentBytes)
        {
            throw new ArgumentException($"上行文件超过 {ReplicationV2Limits.MaxSegmentBytes / 1024 / 1024} MiB 上限。");
        }

        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 64 });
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

        var itemCount = items.GetArrayLength();
        if (itemCount > ReplicationV2Limits.MaxOperations)
        {
            throw new ArgumentException($"上行 items 超过 {ReplicationV2Limits.MaxOperations} 条上限（{itemCount}）。");
        }

        var closedCount = recentClosed.GetArrayLength();
        if (closedCount > ReplicationV2Limits.MaxOperations)
        {
            throw new ArgumentException($"上行 recent_closed 超过 {ReplicationV2Limits.MaxOperations} 条上限（{closedCount}）。");
        }

        var tombstones = root.TryGetProperty("tombstones", out var rawTombstones)
            ? rawTombstones.ValueKind == JsonValueKind.Array
                ? rawTombstones
                : throw new ArgumentException("上行 tombstones 必须为数组。")
            : default;
        var tombstoneCount = tombstones.ValueKind == JsonValueKind.Array ? tombstones.GetArrayLength() : 0;
        if (tombstoneCount > ReplicationV2Limits.MaxOperations)
        {
            throw new ArgumentException($"上行 tombstones 超过 {ReplicationV2Limits.MaxOperations} 条上限（{tombstoneCount}）。");
        }

        return new UplinkSnapshot(
            generatedAt,
            ItemPoolProtocolCapabilities.FromWire(root),
            items.EnumerateArray().Select(value => value.Clone()).ToArray(),
            recentClosed.EnumerateArray().Select(value => value.Clone()).ToArray(),
            tombstoneCount == 0
                ? Array.Empty<JsonElement>()
                : tombstones.EnumerateArray().Select(value => value.Clone()).ToArray());
    }

    private static UplinkItem? ParseUplinkItem(JsonElement value, string generatedAt)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("上行事项必须为对象。");
        }

        var itemId = GetRequiredString(value, "id");
        var wireType = GetRequiredString(value, "item_type");
        var mappedType = MapItemType(wireType);
        if (mappedType is null)
        {
            return null;
        }
        var canonicalType = value.TryGetProperty("canonical_type", out var canonicalTypeValue)
            ? CanonicalItemContract.NormalizeType(GetString(canonicalTypeValue))
            : CanonicalItemContract.Types.Contains(wireType.Trim().ToUpperInvariant())
                ? CanonicalItemContract.NormalizeType(wireType)
            : CanonicalItemContract.TypeForLegacyRow(mappedType);

        // An explicit empty value is valid for a pure-photo record; field absence is not.
        var text = GetRequiredTextField(value, "text");
        var createdAt = value.TryGetProperty("created_at", out var createdAtValue)
            ? NormalizeDateTime(GetString(createdAtValue))
            : generatedAt;
        var businessDate = ReadOptionalString(value, "business_date");
        var photoBusinessDate = !string.IsNullOrWhiteSpace(businessDate)
            ? businessDate
            : createdAt[..Math.Min(10, createdAt.Length)];
        // A 1.0 `原图/...` path is projected only because this source item supplies a date
        // context.  New Android payloads already use {businessDate}/原图/... and stay unchanged.
        var photos = TryReadPhotoArray(value, "photos", photoBusinessDate, out var hasPhotos);
        var rectifyPhotos = TryReadPhotoArray(value, "rectify_photos", photoBusinessDate, out var hasRectifyPhotos);
        var category = value.TryGetProperty("category", out var categoryValue)
            ? GetString(categoryValue)
            : null;
        if (canonicalType == "SITE_ISSUE" && string.IsNullOrWhiteSpace(category))
        {
            throw new ArgumentException("上行 SITE_ISSUE.category 必填。");
        }
        if (canonicalType == "SITE_ISSUE" && !string.IsNullOrWhiteSpace(category) && !IssueCategories.Contains(category))
        {
            throw new ArgumentException("上行 issue 分类无效。");
        }

        var hasStatus = value.TryGetProperty("status", out var statusValue)
            || value.TryGetProperty("canonical_status", out var _);
        var canonicalStatus = value.TryGetProperty("canonical_status", out var canonicalStatusValue)
            ? CanonicalItemContract.NormalizeStatus(GetString(canonicalStatusValue))
            : value.TryGetProperty("status", out statusValue) && !string.IsNullOrWhiteSpace(GetString(statusValue))
                ? CanonicalItemContract.NormalizeStatus(GetString(statusValue))
                : null;
        var status = canonicalStatus is null || !CanonicalItemContract.IsClosureType(canonicalType)
            ? null
            : CanonicalItemContract.LegacyStatus(canonicalStatus);
        var dueAt = ReadTimestampField(value, "due_at");
        var dueUpdatedAt = ReadOptionalString(value, "due_updated_at");
        var remindAt = ReadTimestampField(value, "remind_at");
        var remindUpdatedAt = ReadOptionalString(value, "remind_updated_at");
        var result = ReadOptionalString(value, "result");
        var closedAt = ReadTimestampField(value, "closed_at") ?? "";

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
            hasStatus,
            dueAt,
            value.TryGetProperty("due_at", out _),
            dueUpdatedAt,
            remindAt,
            value.TryGetProperty("remind_at", out _),
            remindUpdatedAt,
            createdAt,
            generatedAt,
            result,
            closedAt)
        {
            CanonicalType = canonicalType,
            CanonicalStatus = canonicalStatus,
            // sj_last_status is a legacy observation column. Preserve the wire spelling there
            // so a 1.0 Chinese status remains observable, while canonical_status remains the
            // authoritative normalized lifecycle value.
            PhoneStatusObservation = value.TryGetProperty("status", out var observedStatus)
                ? GetString(observedStatus).Trim()
                : canonicalStatus ?? "",
            BusinessDate = businessDate,
            CreatedAtMillis = ReadEpochMillis(value, "created_at_ms"),
            UpdatedAtMillis = ReadEpochMillis(value, "updated_at_ms"),
            StatusUpdatedAtMillis = ReadEpochMillis(value, "status_updated_at_ms"),
            DueUpdatedAtMillis = ReadEpochMillis(value, "due_updated_at_ms"),
            RemindUpdatedAtMillis = ReadEpochMillis(value, "remind_updated_at_ms"),
            ClosedAtMillis = ReadEpochMillis(value, "closed_at_ms"),
            Archived = ReadOptionalBoolean(value, "archived") ? 1 : 0,
            HasArchived = value.TryGetProperty("archived", out _),
            PromotedTo = ReadOptionalString(value, "promoted_to"),
            HasPromotedTo = value.TryGetProperty("promoted_to", out _),
            PromotedFrom = ReadOptionalString(value, "promoted_from"),
            HasPromotedFrom = value.TryGetProperty("promoted_from", out _),
        };
    }

    private static UplinkItem CaptureSnapshotStatusForSeparateClose(
        UplinkItem item,
        IReadOnlyDictionary<string, UplinkClose> closesById)
    {
        if (item.CanonicalStatus is not { } status
            || !CanonicalItemContract.IsTerminal(status)
            || !closesById.ContainsKey(item.ItemId))
        {
            return item;
        }

        // recent_closed is the closure authority and needs the win-sync audit source.
        return item with { Status = null, HasStatus = false, CanonicalStatus = null, Result = "", ClosedAt = "" };
    }

    private static PromotionRelationPlan PlanIncomingPromotionRelations(
        IReadOnlyList<ParsedUplinkItem> parsedItems)
    {
        var byId = new Dictionary<string, UplinkItem>(StringComparer.Ordinal);
        var failures = new Dictionary<string, string>(StringComparer.Ordinal);

        void Fail(string itemId, string message)
        {
            if (!failures.ContainsKey(itemId))
            {
                failures[itemId] = message;
            }
        }

        foreach (var parsed in parsedItems)
        {
            if (!byId.TryAdd(parsed.Item.ItemId, parsed.Item))
            {
                Fail(parsed.Item.ItemId, "同一上行快照包含重复 id，无法判定 promotion 对应关系。");
            }
        }

        foreach (var source in byId.Values.Where(item => !string.IsNullOrWhiteSpace(item.PromotedTo)))
        {
            if (source.Archived != 1)
            {
                Fail(source.ItemId, "promoted_to 必须由 archived=true 的来源事项声明。");
            }

            if (source.PromotedFrom.Length != 0)
            {
                Fail(source.ItemId, "promotion 来源不得同时包含 promoted_from。");
            }

            if (source.CanonicalType is not "SITE_FACT" and not "WORK_NOTE")
            {
                Fail(source.ItemId, "仅 SITE_FACT 或 WORK_NOTE 能作为 promotion 来源。");
            }

            if (!byId.TryGetValue(source.PromotedTo, out var target))
            {
                Fail(source.ItemId, $"promoted_to={source.PromotedTo} 未在同批 items 中找到目标。");
                continue;
            }

            if (target.CanonicalType != "WORK_TASK")
            {
                Fail(source.ItemId, "promotion 目标 canonical_type 必须为 WORK_TASK。");
                Fail(target.ItemId, "被 promotion 来源引用的目标不是 WORK_TASK。");
            }

            if (target.Archived != 0)
            {
                Fail(source.ItemId, "promotion 目标不得是 archived 事项。");
                Fail(target.ItemId, "promotion 目标不得是 archived 事项。");
            }

            if (!string.Equals(target.PromotedFrom, source.ItemId, StringComparison.Ordinal))
            {
                Fail(source.ItemId, "promoted_to 与目标 promoted_from 不互相匹配。");
                Fail(target.ItemId, "promoted_from 与来源 promoted_to 不互相匹配。");
            }
        }

        foreach (var target in byId.Values.Where(item => !string.IsNullOrWhiteSpace(item.PromotedFrom)))
        {
            if (target.PromotedTo.Length != 0)
            {
                Fail(target.ItemId, "promotion 目标不得同时包含 promoted_to。");
            }

            if (!byId.TryGetValue(target.PromotedFrom, out var source))
            {
                Fail(target.ItemId, $"promoted_from={target.PromotedFrom} 未在同批 items 中找到来源。");
                continue;
            }

            if (source.Archived != 1 || !string.Equals(source.PromotedTo, target.ItemId, StringComparison.Ordinal))
            {
                Fail(target.ItemId, "promoted_from 与 archived 来源的 promoted_to 不互相匹配。");
                Fail(source.ItemId, "promoted_to 与 promotion 目标不互相匹配。");
            }
        }

        var pairsByItemId = new Dictionary<string, IncomingPromotionPair>(StringComparer.Ordinal);
        foreach (var source in byId.Values.Where(item => !string.IsNullOrWhiteSpace(item.PromotedTo)))
        {
            if (failures.ContainsKey(source.ItemId)
                || !byId.TryGetValue(source.PromotedTo, out var target)
                || failures.ContainsKey(target.ItemId))
            {
                continue;
            }

            var pair = new IncomingPromotionPair(source, target);
            pairsByItemId[source.ItemId] = pair;
            pairsByItemId[target.ItemId] = pair;
        }

        return new PromotionRelationPlan(pairsByItemId, failures);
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

        // Keep the raw timestamp for the epoch fallback.  NormalizeDateTime deliberately
        // keeps the legacy seconds-only display representation, but using that normalized
        // value here would silently truncate a legacy fractional-second close timestamp and
        // make an otherwise matching close event fail acknowledgement.
        var rawClosedAt = value.TryGetProperty("closed_at", out var closedAtValue)
            ? GetString(closedAtValue)
            : generatedAt;
        var closedAt = NormalizeDateTime(rawClosedAt, generatedAt);
        var canonicalStatus = value.TryGetProperty("canonical_status", out var canonicalStatusValue)
            ? CanonicalItemContract.NormalizeStatus(GetString(canonicalStatusValue))
            : "DONE";
        if (!CanonicalItemContract.IsTerminal(canonicalStatus))
        {
            throw new ArgumentException("recent_closed 必须携带终态。");
        }

        var closedAtMillis = ReadEpochMillis(value, "closed_at_ms");
        var statusUpdatedAtMillis = ReadEpochMillis(value, "status_updated_at_ms");
        return new UplinkClose(
            itemId,
            result,
            closedAt,
            canonicalStatus,
            closedAtMillis > 0 ? closedAtMillis : ParseEpochMillis(rawClosedAt),
            statusUpdatedAtMillis > 0
                ? statusUpdatedAtMillis
                : (closedAtMillis > 0 ? closedAtMillis : ParseEpochMillis(rawClosedAt)),
            HasIndependentStatusVersion: statusUpdatedAtMillis > 0);
    }

    private static UplinkMobileTombstone ParseUplinkMobileTombstone(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("tombstone 必须为对象。");
        }

        var itemId = value.TryGetProperty("id", out var id)
            ? GetRequiredString(value, "id")
            : GetRequiredString(value, "item_id");
        var deletedAtMillis = ReadEpochMillis(value, "deleted_at_ms");
        if (deletedAtMillis <= 0)
        {
            var deletedAt = ReadOptionalString(value, "deleted_at");
            if (string.IsNullOrWhiteSpace(deletedAt))
            {
                throw new ArgumentException("tombstone 必须携带 deleted_at_ms 或 deleted_at。");
            }

            deletedAtMillis = ParseEpochMillis(deletedAt);
        }

        var origin = ReadOptionalString(value, "origin");
        origin = string.IsNullOrWhiteSpace(origin) ? "mobile" : origin;
        var lastKnownType = ReadOptionalString(value, "last_known_type");
        if (!string.IsNullOrWhiteSpace(lastKnownType))
        {
            lastKnownType = CanonicalItemContract.NormalizeType(lastKnownType);
        }

        return new UplinkMobileTombstone(itemId, deletedAtMillis, origin, lastKnownType);
    }

    private async Task<ApplyOutcome> ApplySourceItemAsync(
        UplinkItem incoming,
        string source,
        CancellationToken cancellationToken,
        bool isPhoneUplink,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        return await ExecuteWriteAsync(
            (connection, transaction, collector, token) => ApplySourceItemWithinTransactionAsync(
                connection,
                transaction,
                collector,
                incoming,
                source,
                Now(),
                token,
                isPhoneUplink,
                peerCapabilities),
            cancellationToken);
    }

    private async Task<ApplyOutcome> ApplySourceItemWithinTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReplicationCollector collector,
        UplinkItem incoming,
        string source,
        string at,
        CancellationToken cancellationToken,
        bool isPhoneUplink,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        var mobileTombstone = await MobileTombstoneStore.ReadAsync(
            connection,
            transaction,
            incoming.ItemId,
            cancellationToken);
        if (mobileTombstone is not null)
        {
            // v1 has no explicit restore capability. Even a nominally newer snapshot/create
            // must not silently reanimate a delete; leave a diagnostic rather than choosing
            // an arbitrary LWW winner.
            throw new InvalidOperationException(
                $"事项已存在 mobile tombstone（deleted_at_ms={mobileTombstone.DeletedAtMillis}），未实现显式 restore，拒绝复活。");
        }

        var existing = await ReadItemByReferenceAsync(connection, transaction, incoming.ItemId, cancellationToken);
        if (existing is null)
        {
            await InsertSourceItemAsync(connection, transaction, collector, incoming, source, at, cancellationToken);
            if (isPhoneUplink)
            {
                await MobileCounterpartStore.UpsertAsync(
                    connection,
                    transaction,
                    new MobileCounterpart(incoming.ItemId, incoming.ItemId, ParseEpochMillis(at), "phone_ingest"),
                    cancellationToken);
            }
            if (isPhoneUplink && incoming.HasStatus && incoming.CanonicalStatus is { } reported)
            {
                await RecordPhoneLastStatusAsync(
                    connection,
                    transaction,
                    incoming.ItemId,
                    incoming.PhoneStatusObservation,
                    cancellationToken);
            }

            return new ApplyOutcome(
                1,
                0,
                1,
                incoming.CanonicalStatus is { } status && CanonicalItemContract.IsTerminal(status) ? 1 : 0,
                0);
        }

        if (existing.Archived != 0)
        {
            if (HasPromotionRelation(incoming)
                && !IsExactArchivedPromotionReplay(existing, incoming))
            {
                throw new InvalidOperationException(
                    $"归档事项 {incoming.ItemId} 的 promotion 关系与已有关系不一致，已延后。");
            }

            return new ApplyOutcome(Skipped: 1);
        }

        var outcome = await ApplySourceUpdateAsync(
            connection,
            transaction,
            collector,
            existing,
            incoming,
            source,
            at,
            cancellationToken,
            isPhoneUplink,
            peerCapabilities);
        if (isPhoneUplink)
        {
            await MobileCounterpartStore.UpsertAsync(
                connection,
                transaction,
                new MobileCounterpart(existing.Id, incoming.ItemId, ParseEpochMillis(at), "phone_ingest"),
                cancellationToken);
        }

        return outcome;
    }

    private async Task<ApplyOutcome> ApplyPromotionPairAsync(
        IncomingPromotionPair pair,
        string source,
        CancellationToken cancellationToken,
        ItemPoolProtocolCapabilities peerCapabilities,
        IReadOnlyDictionary<string, UplinkClose> closesById)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var resolvedPair = await EnsurePromotionPairCanBeAppliedAsync(connection, transaction, pair, token);
            var at = Now();
            var sourceOutcome = await ApplySourceItemWithinTransactionAsync(
                connection,
                transaction,
                collector,
                CaptureSnapshotStatusForSeparateClose(resolvedPair.Source, closesById),
                source,
                at,
                token,
                isPhoneUplink: true,
                peerCapabilities);
            var targetOutcome = await ApplySourceItemWithinTransactionAsync(
                connection,
                transaction,
                collector,
                CaptureSnapshotStatusForSeparateClose(resolvedPair.Target, closesById),
                source,
                at,
                token,
                isPhoneUplink: true,
                peerCapabilities);
            return sourceOutcome + targetOutcome;
        }, cancellationToken);
    }

    private static async Task<IncomingPromotionPair> EnsurePromotionPairCanBeAppliedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IncomingPromotionPair pair,
        CancellationToken cancellationToken)
    {
        var existingSource = await ReadItemByReferenceAsync(connection, transaction, pair.Source.ItemId, cancellationToken);
        if (existingSource is not null
            && !string.IsNullOrWhiteSpace(existingSource.PromotedTo)
            && !string.Equals(existingSource.PromotedTo, pair.Target.ItemId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"来源事项 {pair.Source.ItemId} 已关联到 {existingSource.PromotedTo}，不能改写为 {pair.Target.ItemId}。");
        }

        if (existingSource is not null
            && existingSource.Archived != 0
            && !IsExactArchivedPromotionReplay(existingSource, pair.Source))
        {
            throw new InvalidOperationException($"来源事项 {pair.Source.ItemId} 已归档但 promotion 关系不一致。");
        }

        var existingTarget = await ReadItemByReferenceAsync(connection, transaction, pair.Target.ItemId, cancellationToken);
        if (existingTarget is null)
        {
            return pair;
        }

        if (existingTarget.Archived != 0)
        {
            throw new InvalidOperationException($"升格目标 {pair.Target.ItemId} 已归档，不能作为活动 WORK_TASK 使用。");
        }

        var sourceReferenceMatches = !string.IsNullOrWhiteSpace(existingTarget.PromotedFrom)
            && (string.Equals(existingTarget.PromotedFrom, pair.Source.ItemId, StringComparison.Ordinal)
                || existingSource is not null
                    && string.Equals(existingTarget.PromotedFrom, existingSource.Id, StringComparison.Ordinal));
        if (!sourceReferenceMatches)
        {
            throw new InvalidOperationException(
                $"升格目标 {pair.Target.ItemId} 已存在但 promoted_from 不匹配，拒绝合并无关事项。");
        }

        // A Windows-created pair may persist its own physical source ID while the Android echo
        // correctly uses that source's origin_ref. They are the same relation; preserve the local
        // physical link rather than rewriting it to a transport reference on every replay.
        return new IncomingPromotionPair(
            pair.Source,
            pair.Target with { HasPromotedFrom = false });
    }

    private static bool HasPromotionRelation(UplinkItem item) =>
        !string.IsNullOrWhiteSpace(item.PromotedTo)
        || !string.IsNullOrWhiteSpace(item.PromotedFrom);

    private static bool IsExactArchivedPromotionReplay(SiteItem existing, UplinkItem incoming) =>
        incoming.HasArchived
        && incoming.Archived != 0
        && (!incoming.HasPromotedTo || string.Equals(existing.PromotedTo, incoming.PromotedTo, StringComparison.Ordinal))
        && (!incoming.HasPromotedFrom || string.Equals(existing.PromotedFrom, incoming.PromotedFrom, StringComparison.Ordinal));

    private async Task<ApplyOutcome> ApplyMobileTombstoneAsync(
        UplinkMobileTombstone incoming,
        CancellationToken cancellationToken)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemByReferenceAsync(connection, transaction, incoming.ItemId, token);
            var existingTombstone = await MobileTombstoneStore.ReadAsync(
                connection,
                transaction,
                incoming.ItemId,
                token);

            // A mobile delete is an LWW operation against the live shared record.  Do this
            // comparison before materialising either the mobile side tombstone or the C2C
            // entity delete: recording an older delete as winning would prevent the newer
            // item from being replicated back later.
            if (existing is not null && incoming.DeletedAtMillis <= existing.UpdatedAtMillis)
            {
                var isExactReplayOfAppliedDelete = existing.Archived != 0
                    && existingTombstone is not null
                    && existingTombstone.DeletedAtMillis >= incoming.DeletedAtMillis;
                if (isExactReplayOfAppliedDelete)
                {
                    return new ApplyOutcome(Skipped: 1);
                }

                throw new InvalidOperationException(
                    $"mobile tombstone deleted_at_ms={incoming.DeletedAtMillis} is not newer than " +
                    $"live updated_at_ms={existing.UpdatedAtMillis}; 已延后。");
            }

            var canonicalType = !string.IsNullOrWhiteSpace(incoming.LastKnownType)
                ? incoming.LastKnownType
                : existing is null
                    ? ""
                    : EffectiveCanonicalType(existing);
            var stored = await MobileTombstoneStore.UpsertGreatestAsync(
                connection,
                transaction,
                new MobileTombstone(
                    incoming.ItemId,
                    existing?.Id ?? "",
                    incoming.DeletedAtMillis,
                    incoming.Origin,
                    canonicalType),
                token);
            var isNewOrNewer = existingTombstone is null
                || incoming.DeletedAtMillis > existingTombstone.DeletedAtMillis;

            var at = Now();
            // An unknown first delete is a durable, successful no-op for the items table, but
            // not for replication: emit the matching C2C entity delete too. Otherwise a C2C
            // peer that has not yet seen this row could later create it and bypass the mobile
            // tombstone retained above.
            if (existing is null)
            {
                if (isNewOrNewer)
                {
                    await MobileTombstoneStore.UpsertC2CItemMarkerAsync(
                        connection,
                        transaction,
                        incoming.ItemId,
                        at,
                        "sj",
                        token);
                    collector.AddRegister(
                        "items",
                        incoming.ItemId,
                        "$entity",
                        "delete",
                        JsonSerializer.SerializeToElement((object?)null),
                        at);
                    await InsertEditLogAsync(
                        connection,
                        transaction,
                        at,
                        "win-sync",
                        "tombstones",
                        incoming.ItemId,
                        "$entity",
                        "delete",
                        "",
                        JsonSerializer.Serialize(new { deleted_at_ms = stored.DeletedAtMillis, origin = stored.Origin }),
                        token);
                }

                return new ApplyOutcome(Skipped: 1);
            }

            var needsArchive = existing.Archived == 0;
            if (!needsArchive && !isNewOrNewer)
            {
                return new ApplyOutcome(Skipped: 1);
            }

            if (needsArchive)
            {
                var values = ToValues(existing);
                var persistedUpdatedAtMillis = Math.Max(existing.UpdatedAtMillis, stored.DeletedAtMillis);
                values["archived"] = 1;
                values["updated_at"] = FormatEpochMillis(persistedUpdatedAtMillis);
                values["updated_at_ms"] = persistedUpdatedAtMillis;
                values["sync_rev"] = existing.SyncRev + 1;
                await UpdateItemAsync(
                    connection,
                    transaction,
                    existing.Id,
                    values,
                    ["archived", "updated_at", "updated_at_ms", "sync_rev"],
                    token);
            }

            // This is a local C2C materialization of a mobile delete, not an attempt to use
            // deleted_at_ms as a C2C version. The C2C journal gets its own entity operation.
            await MobileTombstoneStore.UpsertC2CItemMarkerAsync(
                connection,
                transaction,
                existing.Id,
                at,
                "sj",
                token);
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
                $"手机端删除（deleted_at_ms={stored.DeletedAtMillis}）",
                token);
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "win-sync",
                "items",
                existing.Id,
                "archived",
                "delete",
                existing.Archived.ToString(CultureInfo.InvariantCulture),
                "1",
                token);
            return new ApplyOutcome(
                Updated: needsArchive ? 1 : 0,
                TimelineAppended: 1);
        }, cancellationToken);
    }

    private async Task<ApplyOutcome> ApplyClosureAsync(UplinkClose close, CancellationToken cancellationToken)
    {
        return await ExecuteWriteAsync(async (connection, transaction, collector, token) =>
        {
            var existing = await ReadItemByReferenceAsync(connection, transaction, close.ItemId, token);
            if (existing is null || existing.Archived != 0
                || !CanonicalItemContract.IsClosureType(EffectiveCanonicalType(existing)))
            {
                return new ApplyOutcome(Skipped: 1);
            }

            var existingStatus = EffectiveCanonicalStatus(existing);
            var existingTerminal = CanonicalItemContract.IsTerminal(existingStatus);
            var sameTerminalPayload = existingTerminal
                && string.Equals(existingStatus, close.CanonicalStatus, StringComparison.Ordinal)
                && string.Equals(existing.Result, close.Result, StringComparison.Ordinal)
                && existing.ClosedAtMillis == close.ClosedAtMillis;

            // A v1.1 close owns an independent lifecycle version.  Equal versions are only
            // replay-safe when every terminal field agrees; a different terminal value at the
            // same millisecond must remain pending for a human/conflict path instead of being
            // silently ignored.  A newer source version may legitimately supersede an earlier
            // terminal value (for example DONE -> CANCELLED after a correction).
            if (close.HasIndependentStatusVersion)
            {
                if (close.StatusUpdatedAtMillis < existing.StatusUpdatedAtMillis)
                {
                    throw new InvalidOperationException("status_updated_at_ms 早于本地 lifecycle 版本，已延后。");
                }

                if (close.StatusUpdatedAtMillis == existing.StatusUpdatedAtMillis)
                {
                    if (sameTerminalPayload)
                    {
                        return new ApplyOutcome(Skipped: 1);
                    }

                    throw new InvalidOperationException("同一 status_updated_at_ms 的闭环 lifecycle、结果或 closed_at 冲突，已延后。");
                }
            }
            else if (existingTerminal)
            {
                // Retain legacy 1.0 close compatibility, but do not silently merge a different
                // terminal assertion because it has no independent status version to arbitrate.
                if (sameTerminalPayload)
                {
                    return new ApplyOutcome(Skipped: 1);
                }

                throw new InvalidOperationException("旧闭环事件与已有终态冲突，已延后。");
            }

            var at = Now();
            var values = ToValues(existing);
            values["status"] = CanonicalItemContract.LegacyStatus(close.CanonicalStatus);
            values["canonical_status"] = close.CanonicalStatus;
            values["result"] = close.Result;
            values["closed_at"] = close.ClosedAt;
            values["closed_at_ms"] = close.ClosedAtMillis > 0
                ? close.ClosedAtMillis
                : ParseEpochMillis(close.ClosedAt);
            values["closed_by"] = "sj";
            values["updated_at"] = close.ClosedAt;
            values["updated_at_ms"] = values["closed_at_ms"];
            // Never substitute closed_at_ms for a v1.1 lifecycle version.  A legacy close has
            // no independent status clock, so preserve the local baseline rather than inventing
            // one from its wall-clock close timestamp.
            values["status_updated_at_ms"] = close.HasIndependentStatusVersion
                ? close.StatusUpdatedAtMillis
                : existing.StatusUpdatedAtMillis;
            values["sync_rev"] = existing.SyncRev + 1;
            var fields = new List<string>
            {
                "status", "canonical_status", "result", "closed_at", "closed_at_ms", "closed_by", "status_updated_at_ms",
            };
            if (existing.PendingDecision != 0)
            {
                values["pending_decision"] = 0;
                fields.Add("pending_decision");
            }

            fields.AddRange(["updated_at", "updated_at_ms", "sync_rev"]);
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
            await InsertEditLogAsync(
                connection,
                transaction,
                at,
                "win-sync",
                "items",
                existing.Id,
                "status",
                "update",
                existing.Status,
                ValueString(values, "status"),
                token);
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
        // The body/attachment contract applies to a new record only. An existing pure-photo
        // record may later explicitly clear photos while retaining its already persisted empty
        // body; treating that incremental assertion as a malformed create breaks clear semantics.
        if (string.IsNullOrWhiteSpace(incoming.Text)
            && (incoming.Photos?.Count ?? 0) == 0
            && (incoming.RectifyPhotos?.Count ?? 0) == 0)
        {
            throw new ArgumentException("上行新建空 text 必须带至少一张照片。", nameof(incoming));
        }
        var canonicalType = string.IsNullOrWhiteSpace(incoming.CanonicalType)
            ? CanonicalItemContract.TypeForLegacyRow(incoming.ItemType)
            : CanonicalItemContract.NormalizeType(incoming.CanonicalType);
        var canonicalStatus = string.IsNullOrWhiteSpace(incoming.CanonicalStatus)
            ? CanonicalItemContract.StatusForLegacyRow(incoming.Status ?? "", canonicalType)
            : CanonicalItemContract.NormalizeStatus(incoming.CanonicalStatus);
        var closing = CanonicalItemContract.IsTerminal(canonicalStatus);
        var result = closing && string.IsNullOrWhiteSpace(incoming.Result)
            ? "手机端已闭环（未填写说明）"
            : incoming.Result;
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = incoming.ItemId,
            ["item_type"] = CanonicalItemContract.LegacyType(canonicalType),
            ["text"] = incoming.Text,
            ["photos"] = JsonSerializer.Serialize(incoming.Photos ?? Array.Empty<string>()),
            ["created_at"] = incoming.CreatedAt,
            ["created_by"] = "sj",
            ["site_area"] = "",
            ["linked_node"] = "",
            ["tags"] = "[]",
            ["updated_at"] = incoming.UpdatedAtMillis > 0
                ? FormatEpochMillis(incoming.UpdatedAtMillis)
                : incoming.CreatedAt,
            ["status"] = CanonicalItemContract.IsClosureType(canonicalType)
                ? CanonicalItemContract.LegacyStatus(canonicalStatus)
                : "",
            ["due_at"] = CanonicalItemContract.IsClosureType(canonicalType) ? incoming.DueAt ?? "" : "",
            ["due_updated_at"] = CanonicalItemContract.IsClosureType(canonicalType) && incoming.HasDueAt && incoming.DueUpdatedAtMillis > 0
                ? FormatEpochMillis(incoming.DueUpdatedAtMillis)
                : "",
            ["remind_at"] = CanonicalItemContract.IsClosureType(canonicalType) ? incoming.RemindAt ?? "" : "",
            ["remind_updated_at"] = CanonicalItemContract.IsClosureType(canonicalType) && incoming.HasRemindAt && incoming.RemindUpdatedAtMillis > 0
                ? FormatEpochMillis(incoming.RemindUpdatedAtMillis)
                : "",
            ["priority"] = CanonicalItemContract.IsClosureType(canonicalType) ? "跟进" : "",
            ["owner"] = "",
            ["assigner"] = "",
            ["next_action"] = "",
            ["next_steps"] = "[]",
            ["needs_report"] = 0,
            ["result"] = closing ? result : "",
            ["closed_at"] = closing
                ? (string.IsNullOrWhiteSpace(incoming.ClosedAt) ? incoming.UpdatedAtMillis > 0
                    ? FormatEpochMillis(incoming.UpdatedAtMillis)
                    : incoming.CreatedAt
                    : incoming.ClosedAt)
                : "",
            ["closed_by"] = closing ? "sj" : "",
            ["category"] = canonicalType == "SITE_ISSUE"
                ? (string.IsNullOrWhiteSpace(incoming.Category) ? "安全" : incoming.Category)
                : "",
            ["severity"] = canonicalType == "SITE_ISSUE" ? "一般" : "",
            ["rectify_photos"] = JsonSerializer.Serialize(incoming.RectifyPhotos ?? Array.Empty<string>()),
            ["biz_type"] = "",
            ["source_kind"] = "",
            ["planned_date"] = "",
            // These are a record relation, not a delete/tombstone projection.  Old 1.0 items
            // that lack the additive fields retain the safe empty defaults, while a capable
            // Android promotion carries all three explicitly.
            ["archived"] = incoming.HasArchived ? incoming.Archived : 0,
            ["promoted_to"] = incoming.HasPromotedTo ? incoming.PromotedTo : "",
            ["promoted_from"] = incoming.HasPromotedFrom ? incoming.PromotedFrom : "",
            ["pending_decision"] = 0,
            ["origin_ref"] = "",
            ["sync_rev"] = 1,
            ["canonical_type"] = canonicalType,
            ["canonical_status"] = canonicalStatus,
            ["business_date"] = string.IsNullOrWhiteSpace(incoming.BusinessDate)
                ? incoming.CreatedAt[..Math.Min(10, incoming.CreatedAt.Length)]
                : incoming.BusinessDate,
            ["created_at_ms"] = incoming.CreatedAtMillis > 0 ? incoming.CreatedAtMillis : ParseEpochMillis(incoming.CreatedAt),
            ["updated_at_ms"] = incoming.UpdatedAtMillis > 0 ? incoming.UpdatedAtMillis : ParseEpochMillis(incoming.CreatedAt),
            ["status_updated_at_ms"] = incoming.StatusUpdatedAtMillis > 0
                ? incoming.StatusUpdatedAtMillis
                : (closing
                    ? (incoming.ClosedAtMillis > 0 ? incoming.ClosedAtMillis : ParseEpochMillis(string.IsNullOrWhiteSpace(incoming.ClosedAt) ? incoming.CreatedAt : incoming.ClosedAt))
                    : (incoming.CreatedAtMillis > 0 ? incoming.CreatedAtMillis : ParseEpochMillis(incoming.CreatedAt))),
            ["due_updated_at_ms"] = CanonicalItemContract.IsClosureType(canonicalType) && incoming.HasDueAt
                ? EffectiveEpochMillis(incoming.DueUpdatedAtMillis, incoming.DueUpdatedAt, incoming.GeneratedAt)
                : 0L,
            ["remind_updated_at_ms"] = CanonicalItemContract.IsClosureType(canonicalType) && incoming.HasRemindAt
                ? EffectiveEpochMillis(incoming.RemindUpdatedAtMillis, incoming.RemindUpdatedAt, incoming.GeneratedAt)
                : 0L,
            ["closed_at_ms"] = incoming.ClosedAtMillis > 0
                ? incoming.ClosedAtMillis
                : (closing ? ParseEpochMillis(string.IsNullOrWhiteSpace(incoming.ClosedAt) ? incoming.CreatedAt : incoming.ClosedAt) : 0L),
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
        bool isPhoneUplink,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        var values = ToValues(existing);
        var updateFields = new HashSet<string>(StringComparer.Ordinal);
        var fieldChanges = new List<FieldChange>();
        var timeline = new List<(string Action, string Content)>();
        var closedNow = false;
        var existingCanonicalType = EffectiveCanonicalType(existing);
        var existingCanonicalStatus = EffectiveCanonicalStatus(existing);

        // A common-record type is immutable for its ID.  Promotion is the one deliberate type
        // transition and creates a new WORK_TASK ID while preserving the archived source relation;
        // a normal snapshot must never reuse the source ID and rewrite its type/field contract.
        if (!string.Equals(incoming.CanonicalType, existingCanonicalType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"普通上行 snapshot canonical_type 冲突：已有 {existingCanonicalType}，收到 {incoming.CanonicalType}；请使用新 ID 的 promote 关系。");
        }

        // archived/promoted_* are an ordinary common-record relationship.  They must remain
        // distinct from mobile_tombstones: archiving a promoted source preserves it for audit and
        // relation ACK, whereas a tombstone suppresses all future snapshot resurrection.
        if (incoming.HasArchived && incoming.Archived != existing.Archived)
        {
            values["archived"] = incoming.Archived;
            updateFields.Add("archived");
            fieldChanges.Add(new FieldChange(
                "archived",
                existing.Archived.ToString(CultureInfo.InvariantCulture),
                incoming.Archived.ToString(CultureInfo.InvariantCulture),
                "items",
                "update"));
            timeline.Add((incoming.Archived != 0 ? "archive" : "restore", incoming.Archived != 0
                ? "采集端归档事项。"
                : "采集端恢复归档事项。"));
        }

        if (incoming.HasPromotedTo && !string.Equals(incoming.PromotedTo, existing.PromotedTo, StringComparison.Ordinal))
        {
            values["promoted_to"] = incoming.PromotedTo;
            updateFields.Add("promoted_to");
            fieldChanges.Add(new FieldChange("promoted_to", existing.PromotedTo, incoming.PromotedTo, "items", "update"));
        }

        if (incoming.HasPromotedFrom && !string.Equals(incoming.PromotedFrom, existing.PromotedFrom, StringComparison.Ordinal))
        {
            values["promoted_from"] = incoming.PromotedFrom;
            updateFields.Add("promoted_from");
            fieldChanges.Add(new FieldChange("promoted_from", existing.PromotedFrom, incoming.PromotedFrom, "items", "update"));
        }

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

        if (existingCanonicalType == "SITE_ISSUE" && incoming.Category is { Length: > 0 } category
            && !string.Equals(category, existing.Category, StringComparison.Ordinal))
        {
            values["category"] = category;
            updateFields.Add("category");
            fieldChanges.Add(new FieldChange("category", existing.Category, category, "items", "update"));
            timeline.Add(("note", $"采集端分类：{existing.Category} → {category}"));
        }

        if (existingCanonicalType == "SITE_ISSUE" && incoming.HasRectifyPhotos)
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

        if (incoming.HasStatus && incoming.CanonicalStatus is { } reportedStatus)
        {
            var terminal = CanonicalItemContract.IsTerminal(reportedStatus);
            var currentTerminal = CanonicalItemContract.IsTerminal(existingCanonicalStatus);
            if (terminal)
            {
                var result = string.IsNullOrWhiteSpace(incoming.Result)
                    ? reportedStatus == "CANCELLED" ? "手机端已取消（未填写说明）" : "手机端已闭环（未填写说明）"
                    : incoming.Result;
                var closedAtMillis = incoming.ClosedAtMillis > 0
                    ? incoming.ClosedAtMillis
                    : incoming.UpdatedAtMillis > 0
                        ? incoming.UpdatedAtMillis
                        : ParseEpochMillis(incoming.GeneratedAt);
                var closedAt = string.IsNullOrWhiteSpace(incoming.ClosedAt)
                    ? FormatEpochMillis(closedAtMillis)
                    : incoming.ClosedAt;
                var hasIndependentStatusVersion = peerCapabilities.CanonicalSixStatuses
                    && incoming.StatusUpdatedAtMillis > 0;
                var sameTerminalPayload = currentTerminal
                    && string.Equals(existingCanonicalStatus, reportedStatus, StringComparison.Ordinal)
                    && string.Equals(existing.Result, result, StringComparison.Ordinal)
                    && existing.ClosedAtMillis == closedAtMillis;
                var applyTerminal = true;

                if (peerCapabilities.CanonicalSixStatuses && incoming.StatusUpdatedAtMillis <= 0)
                {
                    throw new InvalidOperationException("canonical_six_statuses 快照的终态必须携带 status_updated_at_ms，已延后。");
                }

                if (hasIndependentStatusVersion)
                {
                    if (incoming.StatusUpdatedAtMillis < existing.StatusUpdatedAtMillis)
                    {
                        throw new InvalidOperationException("status_updated_at_ms 早于本地 lifecycle 版本，已延后。");
                    }

                    if (incoming.StatusUpdatedAtMillis == existing.StatusUpdatedAtMillis)
                    {
                        if (sameTerminalPayload)
                        {
                            applyTerminal = false;
                        }
                        else
                        {
                            throw new InvalidOperationException("同一 status_updated_at_ms 的终态 lifecycle、结果或 closed_at 冲突，已延后。");
                        }
                    }
                }
                else if (currentTerminal)
                {
                    // v1.0 has no independent lifecycle clock. Preserve its replay behavior,
                    // but never use a legacy terminal snapshot to silently merge a conflicting
                    // already-terminal row.
                    if (sameTerminalPayload)
                    {
                        applyTerminal = false;
                    }
                    else
                    {
                        throw new InvalidOperationException("旧终态快照与已有终态冲突，已延后。");
                    }
                }

                if (applyTerminal)
                {
                    var projectedStatus = CanonicalItemContract.IsClosureType(existingCanonicalType)
                        ? CanonicalItemContract.LegacyStatus(reportedStatus)
                        : "";
                    values["canonical_status"] = reportedStatus;
                    values["status"] = projectedStatus;
                    values["result"] = result;
                    values["closed_at"] = closedAt;
                    values["closed_at_ms"] = closedAtMillis;
                    values["closed_by"] = "sj";
                    // Terminal snapshot LWW belongs to status_updated_at_ms.  A legacy snapshot
                    // has no source lifecycle version, so retain the existing baseline rather
                    // than borrowing closed_at_ms as a false lifecycle revision.
                    values["status_updated_at_ms"] = hasIndependentStatusVersion
                        ? incoming.StatusUpdatedAtMillis
                        : existing.StatusUpdatedAtMillis;
                    updateFields.UnionWith([
                        "canonical_status", "status", "result", "closed_at", "closed_at_ms", "closed_by", "status_updated_at_ms"]);
                    fieldChanges.Add(new FieldChange("canonical_status", existingCanonicalStatus, reportedStatus, "items", "update"));
                    if (!string.Equals(existing.Status, projectedStatus, StringComparison.Ordinal))
                    {
                        fieldChanges.Add(new FieldChange("status", existing.Status, projectedStatus, "items", "update"));
                    }

                    fieldChanges.Add(new FieldChange("result", existing.Result, result, "items", "update"));
                    fieldChanges.Add(new FieldChange("closed_at", existing.ClosedAt, closedAt, "items", "update"));
                    fieldChanges.Add(new FieldChange("closed_by", existing.ClosedBy, "sj", "items", "update"));
                    timeline.Add(("status", $"采集端{(reportedStatus == "CANCELLED" ? "取消" : "闭环")}：{result}"));
                    closedNow = true;
                    if (existing.PendingDecision != 0)
                    {
                        values["pending_decision"] = 0;
                        updateFields.Add("pending_decision");
                        fieldChanges.Add(new FieldChange("pending_decision", "1", "0", "items", "update"));
                    }
                }
            }
            else if (!terminal
                && !currentTerminal
                && peerCapabilities.CanonicalSixStatuses
                && incoming.StatusUpdatedAtMillis > 0)
            {
                // 1.1 canonical lifecycle is independently versioned.  Body/extensions may
                // legitimately advance updated_at_ms without participating in this comparison.
                if (incoming.StatusUpdatedAtMillis < existing.StatusUpdatedAtMillis)
                {
                    // stale status observation: keep it as diagnostics/baseline only
                }
                else if (incoming.StatusUpdatedAtMillis == existing.StatusUpdatedAtMillis)
                {
                    if (!string.Equals(reportedStatus, existingCanonicalStatus, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("status 同毫秒版本存在不同值冲突，已延后。");
                    }
                }
                else if (!string.Equals(reportedStatus, existingCanonicalStatus, StringComparison.Ordinal))
                {
                    var projectedStatus = CanonicalItemContract.IsClosureType(existingCanonicalType)
                        ? CanonicalItemContract.LegacyStatus(reportedStatus)
                        : "";
                    values["canonical_status"] = reportedStatus;
                    values["status"] = projectedStatus;
                    values["status_updated_at_ms"] = incoming.StatusUpdatedAtMillis;
                    updateFields.UnionWith(["canonical_status", "status", "status_updated_at_ms"]);
                    fieldChanges.Add(new FieldChange("canonical_status", existingCanonicalStatus, reportedStatus, "items", "update"));
                    if (!string.Equals(existing.Status, projectedStatus, StringComparison.Ordinal))
                    {
                        fieldChanges.Add(new FieldChange("status", existing.Status, projectedStatus, "items", "update"));
                    }

                    timeline.Add(("status", $"采集端状态：{existingCanonicalStatus} → {reportedStatus}"));
                }
            }
            else if (!terminal
                && !currentTerminal
                && isPhoneUplink
                && !peerCapabilities.CanonicalSixStatuses
                && CanonicalItemContract.IsClosureType(existingCanonicalType)
                && reportedStatus is "OPEN" or "FOLLOW_UP"
                && await HasPhoneReportedStatusChangeAsync(
                    connection,
                    transaction,
                    existing.Id,
                    reportedStatus,
                    cancellationToken))
            {
                // A schema-1.0 phone has no independently versioned lifecycle field.  Its first
                // observation is deliberately only a baseline (recorded below); a later visible
                // OPEN/FOLLOW_UP edge is nevertheless user intent and must remain compatible.
                // Do not manufacture status_updated_at_ms from snapshot receipt/update time.
                var projectedStatus = CanonicalItemContract.LegacyStatus(reportedStatus);
                values["canonical_status"] = reportedStatus;
                values["status"] = projectedStatus;
                updateFields.UnionWith(["canonical_status", "status"]);
                if (!string.Equals(existingCanonicalStatus, reportedStatus, StringComparison.Ordinal))
                {
                    fieldChanges.Add(new FieldChange("canonical_status", existingCanonicalStatus, reportedStatus, "items", "update"));
                }

                if (!string.Equals(existing.Status, projectedStatus, StringComparison.Ordinal))
                {
                    fieldChanges.Add(new FieldChange("status", existing.Status, projectedStatus, "items", "update"));
                }

                timeline.Add(("status", $"旧采集端状态：{existingCanonicalStatus} → {reportedStatus}"));
            }

            if (isPhoneUplink)
            {
                await RecordPhoneLastStatusAsync(
                    connection,
                    transaction,
                    existing.Id,
                    incoming.PhoneStatusObservation,
                    cancellationToken);
            }
        }

        if (CanonicalItemContract.IsClosureType(existingCanonicalType))
        {
            ApplyTimeArbitration(
                "due",
                incoming.HasDueAt,
                incoming.DueAt,
                EffectiveEpochMillis(incoming.DueUpdatedAtMillis, incoming.DueUpdatedAt, incoming.GeneratedAt),
                existing.DueAt,
                existing.DueUpdatedAtMillis,
                values,
                updateFields,
                fieldChanges,
                timeline);
            ApplyTimeArbitration(
                "remind",
                incoming.HasRemindAt,
                incoming.RemindAt,
                EffectiveEpochMillis(incoming.RemindUpdatedAtMillis, incoming.RemindUpdatedAt, incoming.GeneratedAt),
                existing.RemindAt,
                existing.RemindUpdatedAtMillis,
                values,
                updateFields,
                fieldChanges,
                timeline);
        }

        if (updateFields.Count == 0 && timeline.Count == 0)
        {
            return new ApplyOutcome(Skipped: 1);
        }

        var incomingUpdatedAtMillis = incoming.UpdatedAtMillis > 0
            ? incoming.UpdatedAtMillis
            : ParseEpochMillis(incoming.GeneratedAt);
        var persistedUpdatedAtMillis = Math.Max(existing.UpdatedAtMillis, incomingUpdatedAtMillis);
        values["updated_at"] = FormatEpochMillis(persistedUpdatedAtMillis);
        values["updated_at_ms"] = persistedUpdatedAtMillis;
        values["sync_rev"] = existing.SyncRev + 1;
        updateFields.UnionWith(["updated_at", "updated_at_ms", "sync_rev"]);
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
        bool incomingPresent,
        string? incomingValue,
        long incomingVersionMillis,
        string currentValue,
        long currentVersionMillis,
        IDictionary<string, object> values,
        ISet<string> updateFields,
        ICollection<FieldChange> fieldChanges,
        ICollection<(string Action, string Content)> timeline)
    {
        // Absence is a no-op. Null/empty is an intentional clear only because the property was
        // present, which prevents a phone that has never received PC times from erasing it.
        if (!incomingPresent || incomingVersionMillis < currentVersionMillis)
        {
            return;
        }

        if (incomingVersionMillis == currentVersionMillis)
        {
            if (!TimeValuesEqual(incomingValue, currentValue))
            {
                // There is no stable revision/event-id tie-breaker in the 1.0 additive payload.
                // Deferring the whole item makes the conflict visible and prevents either side
                // from arbitrarily winning at the same millisecond.
                throw new InvalidOperationException($"{kind} 同毫秒版本存在不同值冲突，已延后。");
            }

            return;
        }

        var valueField = kind == "due" ? "due_at" : "remind_at";
        var stampField = kind == "due" ? "due_updated_at" : "remind_updated_at";
        var millisField = kind == "due" ? "due_updated_at_ms" : "remind_updated_at_ms";
        var normalizedValue = incomingValue ?? "";
        values[valueField] = normalizedValue;
        values[stampField] = FormatEpochMillis(incomingVersionMillis);
        values[millisField] = incomingVersionMillis;
        updateFields.UnionWith([valueField, stampField, millisField]);
        if (!string.Equals(normalizedValue, currentValue, StringComparison.Ordinal))
        {
            timeline.Add(("due", $"采集端提醒：{(string.IsNullOrWhiteSpace(currentValue) ? "无" : currentValue)} → {(string.IsNullOrWhiteSpace(normalizedValue) ? "无" : normalizedValue)}"));
        }

        fieldChanges.Add(new FieldChange(
            $"{valueField},{stampField},{millisField}",
            JsonSerializer.Serialize(new { value = currentValue, version = currentVersionMillis }),
            JsonSerializer.Serialize(new { value = normalizedValue, version = incomingVersionMillis }),
            "items",
            "update"));
    }

    private async Task<int> AcknowledgeOutboxAsync(
        IReadOnlyDictionary<string, UplinkItem> incoming,
        IReadOnlyDictionary<string, UplinkClose> successfulCloses,
        IReadOnlyDictionary<string, UplinkMobileTombstone> incomingTombstones,
        ItemPoolProtocolCapabilities peerCapabilities,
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
                    "create" => item is not null
                        && IsCreateEventAcknowledged(row.Payload, item, peerCapabilities),
                    "promote" => item is not null
                        && IsPromoteEventAcknowledged(row.Payload, item, incoming, peerCapabilities),
                    "close" => successfulCloses.TryGetValue(row.ItemId, out var close)
                        && IsCloseEventAcknowledged(row.Payload, close)
                        || item is not null && IsCloseEventAcknowledged(row.Payload, item),
                    "status" => item is not null && IsStatusEventAcknowledged(row.Payload, item, peerCapabilities),
                    "due" => item is not null && IsTimeEventAcknowledged(row.Payload, item, "due"),
                    "remind" => item is not null && IsTimeEventAcknowledged(row.Payload, item, "remind"),
                    "delete" => await IsDeleteEventAcknowledgedAsync(
                        connection,
                        transaction,
                        row,
                        incomingTombstones,
                        peerCapabilities,
                        token),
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

                if (row.Event is "create" or "promote")
                {
                    // The ACK is the durable proof that this PC-originated common item has a
                    // phone counterpart.  Do not infer that relationship later from a prunable
                    // sync_outbox row.
                    await MobileCounterpartStore.UpsertAsync(
                        connection,
                        transaction,
                        new MobileCounterpart(row.ItemId, row.ItemId, ParseEpochMillis(Now()), "phone_ack"),
                        token);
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

    private static bool IsCreateEventAcknowledged(
        string payload,
        UplinkItem incoming,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        var root = document.RootElement;
        var expectedType = root.TryGetProperty("canonical_type", out var type)
            ? CanonicalItemContract.NormalizeType(GetString(type))
            : root.TryGetProperty("from_note", out _)
                // v1 promote rows predate canonical_type; their event.item_id is always a new task.
                ? "WORK_TASK"
                : CanonicalItemContract.NormalizeType(ReadOptionalString(root, "item_type"));
        var expectedStatus = root.TryGetProperty("canonical_status", out var status)
            ? CanonicalItemContract.NormalizeStatus(GetString(status))
            : string.IsNullOrWhiteSpace(ReadOptionalString(root, "status"))
                ? "OPEN"
                : CanonicalItemContract.NormalizeStatus(ReadOptionalString(root, "status"));
        if (!peerCapabilities.SupportsLosslessCanonicalRecord(expectedType, expectedStatus))
        {
            return false;
        }

        return string.Equals(expectedType, incoming.CanonicalType, StringComparison.Ordinal);
    }

    /**
     * Promote is a two-record relation, not merely a new task that happens to share item_id.
     * Requiring both mobile observations prevents a stale/unrelated WORK_TASK from ACKing and
     * losing the PC outbox event.
     */
    private static bool IsPromoteEventAcknowledged(
        string payload,
        UplinkItem target,
        IReadOnlyDictionary<string, UplinkItem> incoming,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        var root = document.RootElement;
        var fromNote = ReadOptionalString(root, "from_note");
        if (string.IsNullOrWhiteSpace(fromNote)
            || !peerCapabilities.CanonicalFiveTypes
            || !string.Equals(target.CanonicalType, "WORK_TASK", StringComparison.Ordinal)
            || !string.Equals(target.PromotedFrom, fromNote, StringComparison.Ordinal)
            || !incoming.TryGetValue(fromNote, out var source)
            || source.Archived != 1
            || !string.Equals(source.PromotedTo, target.ItemId, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedSourceType = root.TryGetProperty("source_canonical_type", out var sourceType)
            ? CanonicalItemContract.NormalizeType(GetString(sourceType))
            : null;
        if (expectedSourceType is not null
            && !string.Equals(source.CanonicalType, expectedSourceType, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedTargetType = root.TryGetProperty("canonical_type", out var targetType)
            ? CanonicalItemContract.NormalizeType(GetString(targetType))
            : "WORK_TASK";
        return string.Equals(expectedTargetType, target.CanonicalType, StringComparison.Ordinal);
    }

    private static bool IsCloseEventAcknowledged(string payload, UplinkItem incoming)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        return IsCloseEventAcknowledged(
            document.RootElement,
            incoming.CanonicalStatus,
            incoming.Result,
            incoming.ClosedAtMillis > 0 ? incoming.ClosedAtMillis : ParseOptionalEpochMillis(incoming.ClosedAt));
    }

    private static bool IsCloseEventAcknowledged(string payload, UplinkClose incoming)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        return IsCloseEventAcknowledged(
            document.RootElement,
            incoming.CanonicalStatus,
            incoming.Result,
            incoming.ClosedAtMillis > 0 ? incoming.ClosedAtMillis : ParseOptionalEpochMillis(incoming.ClosedAt));
    }

    private static bool IsCloseEventAcknowledged(
        JsonElement payload,
        string? observedStatus,
        string observedResult,
        long observedClosedAtMillis)
    {
        var expectedStatus = payload.TryGetProperty("canonical_status", out var status)
            ? CanonicalItemContract.NormalizeStatus(GetString(status))
            : "DONE";
        if (observedStatus is null
            || !CanonicalItemContract.IsTerminal(observedStatus)
            || !string.Equals(expectedStatus, observedStatus, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedResult = ReadOptionalString(payload, "result");
        if (!string.IsNullOrWhiteSpace(expectedResult)
            && !string.Equals(expectedResult, observedResult, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedClosedAtMillis = ReadEpochMillis(payload, "closed_at_ms");
        if (expectedClosedAtMillis <= 0)
        {
            expectedClosedAtMillis = ParseOptionalEpochMillis(ReadOptionalString(payload, "closed_at"));
        }
        return expectedClosedAtMillis <= 0 || expectedClosedAtMillis == observedClosedAtMillis;
    }

    private static bool IsStatusEventAcknowledged(
        string payload,
        UplinkItem incoming,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        if (!peerCapabilities.CanonicalSixStatuses)
        {
            return false;
        }

        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        var root = document.RootElement;
        var expectedStatus = root.TryGetProperty("canonical_status", out var status)
            ? CanonicalItemContract.NormalizeStatus(GetString(status))
            : throw new InvalidOperationException("status outbox 缺少 canonical_status。");
        if (CanonicalItemContract.IsTerminal(expectedStatus))
        {
            return false;
        }

        var expectedVersion = ReadEpochMillis(root, "status_updated_at_ms");
        if (expectedVersion <= 0
            || incoming.StatusUpdatedAtMillis <= 0
            || !string.Equals(expectedStatus, incoming.CanonicalStatus, StringComparison.Ordinal))
        {
            return false;
        }

        // A later status version only ACKs if the same value remains visible. This makes a newer
        // phone transition safe while preventing a same-ms different-value conflict from being
        // silently treated as delivery.
        return incoming.StatusUpdatedAtMillis >= expectedVersion;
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
        var millisField = kind == "due" ? "due_updated_at_ms" : "remind_updated_at_ms";
        var eventVersion = ReadEpochMillis(document.RootElement, millisField);
        eventVersion = eventVersion > 0 ? eventVersion : ParseOptionalEpochMillis(eventStamp);
        var incomingVersion = kind == "due" ? incoming.DueUpdatedAtMillis : incoming.RemindUpdatedAtMillis;
        incomingVersion = incomingVersion > 0 ? incomingVersion : ParseOptionalEpochMillis(incomingStamp);

        // New peers always advertise epoch-ms versions.  A matching text value cannot ACK a
        // newer clear, nor can an equal-version conflict be silently accepted.  Legacy payloads
        // without either version keep the old value-only acknowledgement path.
        if (eventVersion > 0 && incomingVersion > 0)
        {
            if (incomingVersion != eventVersion)
            {
                return incomingVersion > eventVersion;
            }

            return TimeValuesEqual(incomingValue, eventValue);
        }

        return TimeValuesEqual(incomingValue, eventValue);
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

    private static DownlinkBundle BuildDownlink(
        IReadOnlyList<PendingOutboxRow> entries,
        string now,
        ItemPoolProtocolCapabilities peerCapabilities)
    {
        var events = new List<object>();
        var deferred = new List<string>();
        foreach (var entry in entries)
        {
            using var document = JsonDocument.Parse(entry.Payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("sync_outbox payload 无效。");
            }

            if (!CanSendDownlinkEvent(entry, document.RootElement, peerCapabilities, out var reason))
            {
                deferred.Add($"下行事件 {entry.Id}/{entry.Event}/{entry.ItemId} 已延后：{reason}");
                continue;
            }

            events.Add(new
            {
                @event = entry.Event,
                item_id = entry.ItemId,
                payload = document.RootElement.Clone(),
            });
        }

        return new DownlinkBundle(
            JsonSerializer.Serialize(
                new
                {
                    // Keep the established envelope to make unknown additive fields harmless to
                    // a not-yet-upgraded Android endpoint.
                    schema_version = "1.0",
                    protocol_version = "1.1",
                    capabilities = ItemPoolProtocolCapabilities.Full.ToWireObject(),
                    generated_at = now,
                    events,
                },
                new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            events.Count,
            deferred);
    }

    private static bool CanSendDownlinkEvent(
        PendingOutboxRow entry,
        JsonElement payload,
        ItemPoolProtocolCapabilities peerCapabilities,
        out string reason)
    {
        reason = "";
        if (entry.Event is "create" or "promote")
        {
            string type;
            string status;
            try
            {
                // Promotion payloads written by 1.0 clients did not repeat the target type;
                // their target has always been a new work task. A malformed ordinary create is
                // deferred with a diagnostic instead of aborting the whole export batch.
                var rawType = payload.TryGetProperty("canonical_type", out var typeValue)
                    ? GetString(typeValue)
                    : ReadOptionalString(payload, "item_type");
                type = string.IsNullOrWhiteSpace(rawType) && entry.Event == "promote"
                    ? "WORK_TASK"
                    : CanonicalItemContract.NormalizeType(rawType);
                var rawStatus = payload.TryGetProperty("canonical_status", out var statusValue)
                    ? GetString(statusValue)
                    : ReadOptionalString(payload, "status");
                status = string.IsNullOrWhiteSpace(rawStatus)
                    ? "OPEN"
                    : CanonicalItemContract.NormalizeStatus(rawStatus);
            }
            catch (ArgumentException)
            {
                reason = "事件缺少有效 canonical_type/item_type 或 lifecycle，不能安全下行";
                return false;
            }

            if (!peerCapabilities.SupportsLosslessCanonicalRecord(type, status))
            {
                reason = "对端尚未确认五类型/六状态能力，不能发送不可逆 legacy 投影";
                return false;
            }

            if (entry.Event == "promote" && !peerCapabilities.CanonicalFiveTypes)
            {
                reason = "对端尚未确认新 ID 的升格关系语义";
                return false;
            }
        }

        if (entry.Event == "delete" && !peerCapabilities.Tombstones)
        {
            reason = "对端尚未确认 tombstone 能力";
            return false;
        }

        if (entry.Event == "status")
        {
            if (!peerCapabilities.CanonicalSixStatuses)
            {
                reason = "对端尚未确认 canonical_six_statuses，不能发送 lifecycle 事件";
                return false;
            }

            try
            {
                var status = payload.TryGetProperty("canonical_status", out var statusValue)
                    ? CanonicalItemContract.NormalizeStatus(GetString(statusValue))
                    : throw new ArgumentException();
                if (CanonicalItemContract.IsTerminal(status) || ReadEpochMillis(payload, "status_updated_at_ms") <= 0)
                {
                    reason = "status 事件必须是带独立毫秒版本的非终态 lifecycle";
                    return false;
                }
            }
            catch (ArgumentException)
            {
                reason = "status 事件缺少有效 canonical_status";
                return false;
            }
        }

        if (entry.Event is "due" or "remind")
        {
            var valueField = entry.Event == "due" ? "due_at" : "remind_at";
            if (payload.TryGetProperty(valueField, out var value)
                && value.ValueKind == JsonValueKind.Null
                && !peerCapabilities.FieldPresence)
            {
                reason = "对端尚未确认显式清空时间字段能力";
                return false;
            }
        }

        if (entry.Event == "close"
            && payload.TryGetProperty("canonical_status", out var closeStatus)
            && CanonicalItemContract.NormalizeStatus(GetString(closeStatus)) == "CANCELLED"
            && !peerCapabilities.CanonicalSixStatuses)
        {
            reason = "对端尚未确认 CANCELLED 生命周期能力";
            return false;
        }

        return true;
    }

    private async Task<MobileSnapshot> BuildMobileSnapshotAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = ItemSelect + " WHERE archived=0 AND status<>'已闭环' ORDER BY created_at DESC, id DESC";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var cards = new StringBuilder();
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadSiteItem(reader);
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
            $"<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>手机快照</title>{styles}</head><body><main><h1>工地事项快照</h1>{cards}</main></body></html>");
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

            if (existing is null && entry.Kind is "closure" or "tracking" or "completion")
            {
                existing = await FindBestDailyMatchAsync(
                    connection,
                    transaction,
                    item.Text,
                    item.CreatedAt,
                    entry.Kind switch
                    {
                        "closure" => ["issue"],
                        "completion" => ["task"],
                        _ => ["issue", "task"],
                    },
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
                if (entry.Kind == "completion")
                {
                    // Unmatched "五、今日已完成" entry: deterministic WORK_TASK/DONE recovery
                    // item; persist a diagnostic so the fallback origin stays auditable.
                    await InsertEditLogAsync(
                        connection,
                        transaction,
                        at,
                        "win-ingest",
                        "items",
                        existing.Id,
                        "*",
                        "ingest",
                        "",
                        JsonSerializer.Serialize(new
                        {
                            stream = "daily_items",
                            reason = "五、今日已完成 fallback 恢复项：未匹配既有任务，已按确定性 ID 重建。",
                        }),
                        token,
                        result: "recovered");
                }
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
                    isPhoneUplink: false,
                    ItemPoolProtocolCapabilities.Legacy);
            }
            else if (entry.Kind == "completion")
            {
                // existing is guaranteed non-null here: unmatched completions were inserted (with
                // their recovery diagnostic) by the null branch above.  Closing a confidently
                // matched existing task with the report's completion time/result/photos must not
                // manufacture a duplicate.
                var completionItem = item with
                {
                    Text = existing.Text,
                    HasPhotos = (item.Photos?.Count ?? 0) > 0,
                    Photos = item.Photos,
                    Category = null,
                    Status = "已闭环",
                };
                outcome = await ApplySourceUpdateAsync(
                    connection,
                    transaction,
                    collector,
                    existing,
                    completionItem,
                    "win-ingest",
                    at,
                    token,
                    isPhoneUplink: false,
                    ItemPoolProtocolCapabilities.Legacy);
                await InsertEditLogAsync(
                    connection,
                    transaction,
                    at,
                    "win-ingest",
                    "items",
                    existing.Id,
                    "*",
                    "ingest",
                    "",
                    JsonSerializer.Serialize(new
                    {
                        stream = "daily_items",
                        reason = "五、今日已完成 匹配既有任务并闭环，未新建副本。",
                    }),
                    token,
                    result: "recovered");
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
                    isPhoneUplink: false,
                    ItemPoolProtocolCapabilities.Legacy);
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

    /// <summary>O4：日报匹配先按日期窗口（-30 天至当日）预过滤，再对候选算相似度，避免全表逐行比对。</summary>
    private static async Task<SiteItem?> FindBestDailyMatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string text,
        string entryCreatedAt,
        IReadOnlyList<string> itemTypes,
        CancellationToken cancellationToken)
    {
        var entryMoment = ParseMoment(entryCreatedAt);
        var from = (entryMoment?.AddDays(-30) ?? DateTimeOffset.UtcNow.AddDays(-30)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = (entryMoment ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ItemSelect
            + $" WHERE item_type IN ({string.Join(", ", itemTypes.Select((_, index) => "$type" + index))})"
            + " AND substr(created_at, 1, 10) >= $from AND substr(created_at, 1, 10) <= $to"
            + " ORDER BY created_at DESC";
        for (var index = 0; index < itemTypes.Count; index++)
        {
            command.Parameters.AddWithValue("$type" + index, itemTypes[index]);
        }
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$to", to);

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
                        !string.IsNullOrWhiteSpace(status),
                        null,
                        false,
                        null,
                        null,
                        false,
                        null,
                        createdAt,
                        createdAt,
                        status == "已闭环" ? (string.IsNullOrWhiteSpace(record.Text) ? "日报记载已闭环" : record.Text.Trim()) : "",
                        status == "已闭环" ? createdAt : "");
                    return item with
                    {
                        CanonicalType = CanonicalItemContract.TypeForLegacyRow(itemType),
                        CanonicalStatus = string.IsNullOrWhiteSpace(status)
                            ? null
                            : CanonicalItemContract.NormalizeStatus(status),
                    };
                }));
            }
        }

        // Android's real Markdown grammar uses numbered sections, a category `###` heading,
        // and `####` record headings.  Keep this separate from the legacy "现场记录" grammar:
        // fallback import is a disaster-recovery path, so an unmarked entry is diagnosed instead
        // of being silently collapsed into a note.
        if (TryGetDailySection(sections, "二、现场动态", out var androidSiteActivity))
        {
            for (var index = 0; index < androidSiteActivity.Items.Count; index++)
            {
                var record = androidSiteActivity.Items[index];
                var stableKey = $"daily|{dateText}|二、现场动态|{index + 1}";
                if (!TryMapAndroidSiteActivity(record, out var itemType, out var canonicalType, out var title))
                {
                    entries.Add(new DailySourceEntry(
                        "record",
                        stableKey,
                        null,
                        "",
                        "Android 日报现场记录缺少【事实】或【问题】标记。"));
                    continue;
                }

                var itemText = JoinDailyOriginalText(title, record.Text);
                var category = canonicalType == "SITE_ISSUE"
                    ? NormalizeDailyCategory(record.Category) ?? InferCategory(itemText)
                    : null;
                var photos = NormalizePhotoList(record.Photos, dateText);
                var status = DailyStatus(title, itemType);
                var itemId = DeterministicId(createdAt, stableKey);
                entries.Add(CreateDailySourceEntry(
                    "record",
                    stableKey,
                    () => CreateDailyRecordItem(
                        itemId,
                        itemType,
                        canonicalType,
                        itemText,
                        photos,
                        category,
                        status,
                        createdAt)));
            }
        }

        if (TryGetDailySection(sections, "三、新增工作任务", out var androidNewTasks))
        {
            for (var index = 0; index < androidNewTasks.Items.Count; index++)
            {
                var record = androidNewTasks.Items[index];
                var stableKey = $"daily|{dateText}|三、新增工作任务|{index + 1}";
                var itemText = JoinDailyOriginalText(record.Title, record.Text);
                var photos = NormalizePhotoList(record.Photos, dateText);
                var itemId = DeterministicId(createdAt, stableKey);
                entries.Add(CreateDailySourceEntry(
                    "record",
                    stableKey,
                    () => CreateDailyRecordItem(
                        itemId,
                        "task",
                        "WORK_TASK",
                        itemText,
                        photos,
                        null,
                        DailyStatus(record.Title, "task"),
                        createdAt)));
            }
        }

        // Progress headings are task observations rather than a separate Windows-only object in
        // the mobile fallback.  The normal daily matching path updates a confidently matching
        // task; otherwise it retains an independent WORK_TASK instead of guessing a merge.
        if (TryGetDailySection(sections, "四、任务进展", out var androidProgress))
        {
            for (var index = 0; index < androidProgress.Items.Count; index++)
            {
                var record = androidProgress.Items[index];
                var stableKey = $"daily|{dateText}|四、任务进展|{index + 1}";
                var itemText = JoinDailyOriginalText(record.Title, record.Text);
                var item = CreateDailyRecordItem(
                    DeterministicId(createdAt, stableKey),
                    "task",
                    "WORK_TASK",
                    itemText,
                    NormalizePhotoList(record.Photos, dateText),
                    null,
                    DailyStatus(record.Text, "task"),
                    createdAt);
                entries.Add(new DailySourceEntry("tracking", stableKey, item, DailyContentHash("tracking", item)));
            }
        }

        // Android's "五、今日已完成" lists WORK_TASK records closed that day.  Fallback import
        // first tries the deterministic recovery id / an already-mapped stable key, then a
        // confident text match against an existing task so the open task is closed without
        // creating a duplicate; an unmatched entry becomes its own deterministic WORK_TASK/DONE
        // recovery item carrying the available completion time, result text and photos.
        if (TryGetDailySection(sections, "五、今日已完成", out var androidCompleted))
        {
            for (var index = 0; index < androidCompleted.Items.Count; index++)
            {
                var record = androidCompleted.Items[index];
                var stableKey = $"daily|{dateText}|五、今日已完成|{index + 1}";
                var itemText = JoinDailyOriginalText(record.Title, record.Text);
                var photos = NormalizePhotoList(record.Photos, dateText);
                entries.Add(CreateDailySourceEntry(
                    "completion",
                    stableKey,
                    () => CreateDailyCompletedItem(
                        DeterministicId(createdAt, stableKey),
                        itemText,
                        photos,
                        createdAt)));
            }
        }

        if (TryGetDailySection(sections, "八、重要决定与复盘素材", out var androidWorkNotes))
        {
            for (var index = 0; index < androidWorkNotes.Items.Count; index++)
            {
                var record = androidWorkNotes.Items[index];
                var stableKey = $"daily|{dateText}|八、重要决定与复盘素材|{index + 1}";
                var itemId = DeterministicId(createdAt, stableKey);
                entries.Add(CreateDailySourceEntry(
                    "record",
                    stableKey,
                    () => CreateDailyRecordItem(
                        itemId,
                        "note",
                        "WORK_NOTE",
                        JoinDailyOriginalText(record.Title, record.Text),
                        NormalizePhotoList(record.Photos, dateText),
                        null,
                        "",
                        createdAt)));
            }
        }

        if (TryGetDailySection(sections, "问题闭环", out var closures))
        {
            for (var index = 0; index < closures.Items.Count; index++)
            {
                var record = closures.Items[index];
                var (title, inlineResult) = SplitDailyClosure(record.Title);
                var result = ResolveDailyClosureResult(record, inlineResult);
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
                        true,
                        null,
                        false,
                        null,
                        null,
                        false,
                        null,
                        createdAt,
                        createdAt,
                        string.IsNullOrWhiteSpace(result) ? "日报记载已闭环" : result,
                        createdAt);
                    return item with
                    {
                        CanonicalType = "SITE_ISSUE",
                        CanonicalStatus = "DONE",
                    };
                }));
            }
        }

        if (TryGetDailySection(sections, "仍需跟踪", out var tracking))
        {
            for (var index = 0; index < tracking.Items.Count; index++)
            {
                var record = tracking.Items[index];
                var stableKey = $"daily|{dateText}|仍需跟踪|{index + 1}";
                var item = new UplinkItem(
                    DeterministicId(createdAt, stableKey),
                    "task",
                    NormalizeDailyTrackingText(record.Title),
                    Array.Empty<string>(),
                    true,
                    null,
                    Array.Empty<string>(),
                    false,
                    "跟进中",
                    true,
                    null,
                    false,
                    null,
                    null,
                    false,
                    null,
                    createdAt,
                    createdAt,
                    "",
                    "");
                item = item with
                {
                    CanonicalType = "WORK_TASK",
                    CanonicalStatus = "FOLLOW_UP",
                };
                entries.Add(new DailySourceEntry("tracking", stableKey, item, DailyContentHash("tracking", item)));
            }
        }

        // A front matter that claims completed tasks must actually be backed by section-five
        // extraction; otherwise the completed WORK_TASKs would be silently lost while the daily
        // hash advanced past them.
        var completedExtracted = entries.Count(entry => entry.Kind == "completion" && entry.Item is not null);
        if (completedExtracted == 0
            && front.TryGetValue("completed_tasks", out var claimedCompleted)
            && int.TryParse(claimedCompleted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var claimedCompletedCount)
            && claimedCompletedCount > 0)
        {
            throw new ArgumentException("front matter 声明 completed_tasks 非零，但「五、今日已完成」未提取到任何已完成任务。");
        }

        var sectionsJson = JsonSerializer.Serialize(sections.ToDictionary(
            pair => pair.Key,
            pair => new { raw = pair.Value.Raw, items = pair.Value.Items }));
        if (!entries.Any(entry => entry.Item is not null) && !DeclaresZeroDailyBusinessRecords(front))
        {
            throw new ArgumentException("日报未提取任何事项，且 front matter 未明确声明业务记录计数均为零。");
        }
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

            sections[current] = new DailySection(raw, ParseDailyEntries(raw));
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

    /// <summary>
    /// Android's generated logs place a category at H3 and actual records at H4.  Prefer the
    /// H4 grammar when present so category labels cannot accidentally become note bodies.  The
    /// older H3-entry and bullet grammars remain below for previously imported logs.
    /// </summary>
    private static IReadOnlyList<DailyEntry> ParseDailyEntries(string raw)
    {
        if (Regex.IsMatch(raw, "(?m)^####\\s+"))
        {
            var parsed = new List<DailyEntry>();
            string? category = null;
            string? title = null;
            var content = new List<string>();

            void FlushRecord()
            {
                if (title is null)
                {
                    return;
                }

                var body = string.Join("\n", content).Trim();
                parsed.Add(new DailyEntry(title, body, ExtractImages($"{title}\n{body}"), category));
            }

            foreach (var line in raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                var categoryMatch = Regex.Match(line, "^###\\s+【(安全|质量|进度|协调)】");
                if (categoryMatch.Success)
                {
                    category = categoryMatch.Groups[1].Value;
                    continue;
                }

                var recordMatch = Regex.Match(line, "^####\\s+(.+)$");
                if (recordMatch.Success)
                {
                    FlushRecord();
                    title = recordMatch.Groups[1].Value.Trim();
                    content.Clear();
                    continue;
                }

                if (title is not null)
                {
                    content.Add(line);
                }
            }

            FlushRecord();
            return parsed;
        }

        var headings = Regex.Split(raw, "(?m)^###\\s+");
        if (headings.Length > 1)
        {
            return headings
                .Skip(1)
                .Select(chunk =>
                {
                    var lines = chunk.Trim().Split('\n');
                    var title = lines.Length == 0 ? "" : lines[0].Trim();
                    var content = string.Join("\n", lines.Skip(1)).Trim();
                    return new DailyEntry(title, content, ExtractImages(chunk));
                })
                .ToArray();
        }

        return raw
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim())
            .Select(value => new DailyEntry(value, "", ExtractImages(value)))
            .ToArray();
    }

    private static bool TryGetDailySection(
        IReadOnlyDictionary<string, DailySection> sections,
        string expectedTitle,
        out DailySection section)
    {
        var expected = NormalizeDailySectionTitle(expectedTitle);
        foreach (var pair in sections)
        {
            if (string.Equals(NormalizeDailySectionTitle(pair.Key), expected, StringComparison.Ordinal))
            {
                section = pair.Value;
                return true;
            }
        }

        section = default!;
        return false;
    }

    private static string NormalizeDailySectionTitle(string value) =>
        Regex.Replace(
            Regex.Replace(value.Trim(), @"[（(][^）)]*[）)]", "").Trim(),
            @"^[一二三四五六七八九十]+、",
            "");

    private static bool TryMapAndroidSiteActivity(
        DailyEntry entry,
        out string itemType,
        out string canonicalType,
        out string title)
    {
        var raw = entry.Title.Trim();
        if (raw.StartsWith("【事实】", StringComparison.Ordinal))
        {
            itemType = "note";
            canonicalType = "SITE_FACT";
            title = raw["【事实】".Length..].Trim();
            return !string.IsNullOrWhiteSpace(title);
        }

        if (raw.StartsWith("【问题】", StringComparison.Ordinal))
        {
            itemType = "issue";
            canonicalType = "SITE_ISSUE";
            title = raw["【问题】".Length..].Trim();
            return !string.IsNullOrWhiteSpace(title);
        }

        itemType = "";
        canonicalType = "";
        title = "";
        return false;
    }

    private static string? NormalizeDailyCategory(string? category) => category?.Trim() switch
    {
        "安全" or "质量" or "进度" or "协调" => category.Trim(),
        _ => null,
    };

    private static string NormalizeDailyTrackingText(string value) =>
        Regex.Replace(value.Trim(), @"[（(]\s*自\s+.*?[）)]$", "").Trim();

    private static string ResolveDailyClosureResult(DailyEntry entry, string inlineResult)
    {
        if (!string.Equals(inlineResult, entry.Title.Trim(), StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(inlineResult))
        {
            return inlineResult;
        }

        var resolution = Regex.Match(entry.Text, "(?m)^[-*]\\s*闭环措施[：:]\\s*(.+)$");
        if (resolution.Success)
        {
            return resolution.Groups[1].Value.Trim();
        }

        return string.IsNullOrWhiteSpace(entry.Text) ? "日报记载已闭环" : entry.Text.Trim();
    }

    private static bool DeclaresZeroDailyBusinessRecords(IReadOnlyDictionary<string, string> front)
    {
        string[] keys = [
            "site_records",
            "site_facts",
            "site_issues",
            "work_tasks",
            "work_notes",
            "completed_tasks",
            "closed_issues",
        ];
        return keys.All(key => front.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            && count == 0);
    }

    /// <summary>
    /// Builds the deterministic WORK_TASK/DONE recovery item for Android's "五、今日已完成".
    /// The completion time is the report's generated time, the result text is the entry body,
    /// and photo references from the entry are preserved.
    /// </summary>
    private static UplinkItem CreateDailyCompletedItem(
        string itemId,
        string text,
        IReadOnlyList<string> photos,
        string createdAt)
    {
        var item = new UplinkItem(
            itemId,
            "task",
            text,
            photos,
            photos.Count > 0,
            null,
            Array.Empty<string>(),
            false,
            "已闭环",
            true,
            null,
            false,
            null,
            null,
            false,
            null,
            createdAt,
            createdAt,
            string.IsNullOrWhiteSpace(text) ? "日报记载已完成" : text,
            createdAt);
        return item with
        {
            CanonicalType = "WORK_TASK",
            CanonicalStatus = "DONE",
        };
    }

    private static UplinkItem CreateDailyRecordItem(
        string itemId,
        string itemType,
        string canonicalType,
        string text,
        IReadOnlyList<string> photos,
        string? category,
        string status,
        string createdAt)
    {
        var item = new UplinkItem(
            itemId,
            itemType,
            text,
            photos,
            photos.Count > 0,
            category,
            Array.Empty<string>(),
            false,
            status,
            !string.IsNullOrWhiteSpace(status),
            null,
            false,
            null,
            null,
            false,
            null,
            createdAt,
            createdAt,
            status == "已闭环" ? text : "",
            status == "已闭环" ? createdAt : "");
        return item with
        {
            CanonicalType = canonicalType,
            CanonicalStatus = string.IsNullOrWhiteSpace(status)
                ? null
                : CanonicalItemContract.NormalizeStatus(status),
        };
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
        if (segments.Length == 0
            || segments[0] == "工地记录"
            || segments.Any(segment => segment is "." or ".."))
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

    private static long ReadEpochMillis(JsonElement value, string field)
    {
        if (!value.TryGetProperty(field, out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            return 0L;
        }

        return raw.ValueKind switch
        {
            JsonValueKind.Number when raw.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(raw.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) => text,
            _ => throw new ArgumentException($"{field} 必须为 epoch milliseconds。"),
        };
    }

    private static bool ReadOptionalBoolean(JsonElement value, string field)
    {
        if (!value.TryGetProperty(field, out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return raw.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when raw.TryGetInt32(out var number) && number is 0 or 1 => number == 1,
            JsonValueKind.String when raw.GetString()?.Trim() is "0" or "false" or "FALSE" => false,
            JsonValueKind.String when raw.GetString()?.Trim() is "1" or "true" or "TRUE" => true,
            _ => throw new ArgumentException($"{field} 必须为布尔值。"),
        };
    }

    private static string? MapItemType(string sourceType) => sourceType.Trim().ToUpperInvariant() switch
    {
        "SITE_ISSUE" => "issue",
        "SITE_FACT" => "note",
        "WORK_TASK" => "task",
        "WORK_NOTE" => "note",
        "DAILY_REMINDER" => "task",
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

    /// <summary>
    /// Unlike identifiers, a record body may intentionally be empty when it contains only
    /// photos.  The field itself still has to be present and a JSON string so a malformed
    /// object cannot silently become an empty note.
    /// </summary>
    private static string GetRequiredTextField(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var raw) || raw.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"缺少或无效的 {property}。");
        }

        return raw.GetString() ?? "";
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

    private static long EffectiveEpochMillis(long incomingMillis, string? incomingStamp, string generatedAt) =>
        incomingMillis > 0
            ? incomingMillis
            : ParseEpochMillis(EffectiveStamp(incomingStamp, generatedAt));

    private static long ParseOptionalEpochMillis(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0L;
        }

        return ParseMoment(value)?.ToUnixTimeMilliseconds() ?? 0L;
    }

    private static bool TimeValuesEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
        }

        var leftMoment = ParseMoment(left);
        var rightMoment = ParseMoment(right);
        return leftMoment is not null && rightMoment is not null
            ? leftMoment.Value.ToUnixTimeMilliseconds() == rightMoment.Value.ToUnixTimeMilliseconds()
            : string.Equals(left, right, StringComparison.Ordinal);
    }

    private static string EffectiveCanonicalType(SiteItem item) =>
        string.IsNullOrWhiteSpace(item.CanonicalType)
            ? CanonicalItemContract.TypeForLegacyRow(item.ItemType)
            : CanonicalItemContract.NormalizeType(item.CanonicalType);

    private static string EffectiveCanonicalStatus(SiteItem item) =>
        string.IsNullOrWhiteSpace(item.CanonicalStatus)
            ? CanonicalItemContract.StatusForLegacyRow(item.Status, EffectiveCanonicalType(item))
            : CanonicalItemContract.NormalizeStatus(item.CanonicalStatus);

    private static async Task<bool> HasPhoneReportedStatusChangeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string itemId,
        string reportedStatus,
        CancellationToken cancellationToken)
    {
        // The first actual phone report establishes an observation baseline only.  An HTML
        // snapshot is display-only and must never count as evidence that the phone has seen a
        // PC state; otherwise a stale phone state can be mistaken for a user change.
        var lastReported = await ReadPhoneLastStatusAsync(connection, transaction, itemId, cancellationToken);
        if (string.IsNullOrWhiteSpace(lastReported))
        {
            return false;
        }

        try
        {
            return !string.Equals(
                CanonicalItemContract.NormalizeStatus(lastReported),
                reportedStatus,
                StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            // A pre-canonical database can contain a nonstandard historic observation. It must
            // never be treated as a matching canonical observation merely because it is opaque.
            return !string.Equals(lastReported, reportedStatus, StringComparison.Ordinal);
        }
    }

    private static string ValueString(IReadOnlyDictionary<string, object> values, string field) =>
        values.TryGetValue(field, out var value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
            : "";

    private static string NormalizeDateTime(string value, string fallback = "") =>
        ParseProtocolMoment(value, fallback)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses the wire timestamp without discarding fractional seconds.  The textual legacy
    /// projection intentionally remains second-granular, while conflict resolution and ACK
    /// must retain the actual epoch-millisecond value supplied by an older peer.
    /// </summary>
    private static DateTimeOffset ParseProtocolMoment(string value, string fallback = "")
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

        return parsed;
    }

    private static long ParseEpochMillis(string value) => ParseProtocolMoment(value).ToUnixTimeMilliseconds();

    private static string FormatEpochMillis(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value)
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseMoment(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            ? parsed
            : null;

    private static string Now() => SiteClock.Now();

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

    private Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) =>
        SqliteWriteTransaction.RunWithReplicationAsync(connections, operation, cancellationToken);

    private async Task RecordPeerCapabilitiesAsync(
        ItemPoolProtocolCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        await ExecuteWriteAsync(async (connection, transaction, _, token) =>
        {
            await ItemPoolProtocolCapabilities.WriteAsync(connection, transaction, capabilities, token);
            return 0;
        }, cancellationToken);
    }

    private static async Task<bool> IsDeleteEventAcknowledgedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PendingOutboxRow row,
        IReadOnlyDictionary<string, UplinkMobileTombstone> incomingTombstones,
        ItemPoolProtocolCapabilities peerCapabilities,
        CancellationToken cancellationToken)
    {
        if (!peerCapabilities.Tombstones
            || !incomingTombstones.TryGetValue(row.ItemId, out var observed)
            || !IsDeleteEventVersionAcknowledged(row.Payload, observed))
        {
            return false;
        }

        // A remote echo alone is insufficient: only ACK once the local shared item is no
        // longer active, otherwise a stale/incorrect mapping could discard the sole delete
        // outbox row while leaving the record revivable on this endpoint.
        var local = await ReadItemByReferenceAsync(connection, transaction, row.ItemId, cancellationToken);
        return local is not null && local.Archived != 0;
    }

    private static bool IsDeleteEventVersionAcknowledged(string payload, UplinkMobileTombstone observed)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("sync_outbox payload 无效。");
        }

        var expectedDeletedAtMillis = ReadEpochMillis(document.RootElement, "deleted_at_ms");
        if (expectedDeletedAtMillis <= 0)
        {
            var deletedAt = ReadOptionalString(document.RootElement, "deleted_at");
            expectedDeletedAtMillis = string.IsNullOrWhiteSpace(deletedAt)
                ? 0L
                : ParseEpochMillis(deletedAt);
        }

        if (expectedDeletedAtMillis <= 0 || observed.DeletedAtMillis < expectedDeletedAtMillis)
        {
            return false;
        }

        var expectedType = ReadOptionalString(document.RootElement, "last_known_type");
        return string.IsNullOrWhiteSpace(expectedType)
            || string.IsNullOrWhiteSpace(observed.LastKnownType)
            || string.Equals(
                CanonicalItemContract.NormalizeType(expectedType),
                observed.LastKnownType,
                StringComparison.Ordinal);
    }

    private async Task<ItemPoolProtocolCapabilities> ReadPeerCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        return await ItemPoolProtocolCapabilities.ReadAsync(connection, null, cancellationToken);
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
        command.CommandText = $"INSERT INTO items({ItemSurface.SelectClause}) VALUES({string.Join(", ", ItemSurface.AllColumns.Select(column => "$" + column))})";
        foreach (var column in ItemSurface.AllColumns)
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
        var ordered = ItemSurface.AllColumns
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

        var dedupeKey = stream + "|" + itemId;
        if (_lastRecordedFailureReason.TryGetValue(dedupeKey, out var previous)
            && string.Equals(previous, reason, StringComparison.Ordinal))
        {
            return; // 同一失败重复出现：只计数，不再写 edit_log
        }
        _lastRecordedFailureReason[dedupeKey] = reason;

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

    private static Dictionary<string, object> ToValues(SiteItem item) => ItemSurface.ToValues(item);

    private static SiteItem ReadSiteItem(SqliteDataReader reader) => ItemSurface.ReadSiteItem(reader);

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
        ItemPoolProtocolCapabilities Capabilities,
        IReadOnlyList<JsonElement> RawItems,
        IReadOnlyList<JsonElement> RawRecentClosed,
        IReadOnlyList<JsonElement> RawTombstones);

    private sealed record ParsedUplinkItem(string FailureId, UplinkItem Item);

    private sealed record IncomingPromotionPair(UplinkItem Source, UplinkItem Target);

    private sealed record PromotionRelationPlan(
        IReadOnlyDictionary<string, IncomingPromotionPair> PairsByItemId,
        IReadOnlyDictionary<string, string> FailuresByItemId);

    private sealed record DownlinkBundle(
        string Content,
        int EventCount,
        IReadOnlyList<string> Deferred);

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
        bool HasStatus,
        string? DueAt,
        bool HasDueAt,
        string? DueUpdatedAt,
        string? RemindAt,
        bool HasRemindAt,
        string? RemindUpdatedAt,
        string CreatedAt,
        string GeneratedAt,
        string Result,
        string ClosedAt)
    {
        public string CanonicalType { get; init; } = "";
        public string? CanonicalStatus { get; init; }
        public string PhoneStatusObservation { get; init; } = "";
        public string BusinessDate { get; init; } = "";
        public long CreatedAtMillis { get; init; }
        public long UpdatedAtMillis { get; init; }
        public long StatusUpdatedAtMillis { get; init; }
        public long DueUpdatedAtMillis { get; init; }
        public long RemindUpdatedAtMillis { get; init; }
        public long ClosedAtMillis { get; init; }
        public int Archived { get; init; }
        public bool HasArchived { get; init; }
        public string PromotedTo { get; init; } = "";
        public bool HasPromotedTo { get; init; }
        public string PromotedFrom { get; init; } = "";
        public bool HasPromotedFrom { get; init; }
    }

    private sealed record UplinkClose(
        string ItemId,
        string Result,
        string ClosedAt,
        string CanonicalStatus,
        long ClosedAtMillis,
        long StatusUpdatedAtMillis,
        bool HasIndependentStatusVersion);

    private sealed record UplinkMobileTombstone(
        string ItemId,
        long DeletedAtMillis,
        string Origin,
        string LastKnownType);

    private sealed record PendingOutboxRow(long Id, string Event, string ItemId, string Payload);

    private sealed record MobileSnapshot(string Html);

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

    private sealed record DailyEntry(
        string Title,
        string Text,
        IReadOnlyList<string> Photos,
        string? Category = null);
}
