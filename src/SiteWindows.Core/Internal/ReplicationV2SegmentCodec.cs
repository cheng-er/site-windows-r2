using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed record ValidatedV2Batch(string BatchId, int OpCount);

internal sealed record ValidatedV2Operation(
    long RelaySeq,
    string OpId,
    string OriginDeviceId,
    long OriginSeq,
    string BatchId,
    string Table,
    string ItemId,
    string Field,
    string Kind,
    JsonElement Value,
    long LogicalVersion,
    string BaseOpId,
    string CreatedAt);

internal sealed record ValidatedV2Segment(
    string DeviceId,
    string EndpointGeneration,
    string SegmentId,
    long FromRelaySeq,
    long ToRelaySeq,
    string CreatedAt,
    IReadOnlyList<ValidatedV2Batch> Batches,
    IReadOnlyList<ValidatedV2Operation> Operations);

/// <summary>CR-034 B2：完整 replacement batch 的跨操作结构验证结果。</summary>
internal sealed record ValidatedGenerationBatch(string Generation, IReadOnlyList<string> NodeIds);

/// <summary>
/// CR-034 B2：候选 replacement batch 的跨操作结构验证。只由候选 replacement batch 的调用方显式调用；
/// 普通本代 create batch（有 plan_generation_id/set 而无 marker）不经过这里，全局 codec 只做元组校验。
/// 所有失败都以 DomainInvariantViolation 抛出，且不触碰任何数据库。
/// </summary>
internal static class ReplicationV2GenerationBatch
{
    /// <summary>CR-034 B2：设计 31 §5.3 冻结的 20 个进度节点复制字段 + plan_generation_id，共 21 个。
    /// 与 ReplicationSurface.ProgressNodeFields 保持一致。</summary>
    private static readonly HashSet<string> NodeFieldSet =
        new(ReplicationSurface.ProgressNodeFields, StringComparer.Ordinal);

    public static ValidatedGenerationBatch Validate(IReadOnlyList<ValidatedV2Operation> operations)
    {
        if (operations is null || operations.Count == 0)
        {
            throw Violation("replacement batch 为空。");
        }

        var markers = operations
            .Where(op => string.Equals(op.Table, "progress_nodes", StringComparison.Ordinal)
                && string.Equals(op.ItemId, "$plan", StringComparison.Ordinal)
                && string.Equals(op.Field, "$generation", StringComparison.Ordinal)
                && string.Equals(op.Kind, "replace_generation", StringComparison.Ordinal))
            .ToArray();
        if (markers.Length != 1)
        {
            throw Violation($"replacement batch 必须恰好 1 个 marker（实际 {markers.Length} 个）。");
        }

        var marker = markers[0];

        // 同一事务身份：batch_id、origin_device_id、logical_version、created_at 全批一致。
        foreach (var op in operations)
        {
            if (!string.Equals(op.BatchId, marker.BatchId, StringComparison.Ordinal)
                || !string.Equals(op.OriginDeviceId, marker.OriginDeviceId, StringComparison.Ordinal)
                || op.LogicalVersion != marker.LogicalVersion
                || !string.Equals(op.CreatedAt, marker.CreatedAt, StringComparison.Ordinal))
            {
                throw Violation(
                    $"replacement batch 身份不一致（期望 batch_id={marker.BatchId}, origin={marker.OriginDeviceId},"
                    + $" logical_version={marker.LogicalVersion}, created_at={marker.CreatedAt}）。");
            }
        }

        // marker batch 禁止其他表。
        foreach (var op in operations)
        {
            if (!string.Equals(op.Table, "progress_nodes", StringComparison.Ordinal))
            {
                throw Violation($"replacement batch 混入其他表 {op.Table}。");
            }
        }

        // 同一 batch 内任何 (tbl,item_id,field) 寄存器必须唯一，包括声明集合外允许的 $entity/delete。
        var registers = new HashSet<(string Table, string ItemId, string Field)>();
        foreach (var op in operations)
        {
            if (!registers.Add((op.Table, op.ItemId, op.Field)))
            {
                throw Violation($"replacement batch 重复寄存器 ({op.Table},{op.ItemId},{op.Field})。");
            }
        }

        if (!marker.Value.TryGetProperty("plan_generation_id", out var generationElement)
            || generationElement.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw Violation("marker 缺少合法 plan_generation_id。");
        }

        var generation = generationElement.GetString()!;
        if (!marker.Value.TryGetProperty("node_ids", out var nodeIdsElement)
            || nodeIdsElement.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw Violation("marker 缺少合法 node_ids。");
        }

        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in nodeIdsElement.EnumerateArray())
        {
            if (element.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw Violation("marker node_ids 含非字符串项。");
            }

            var nodeId = element.GetString()!;
            if (string.IsNullOrEmpty(nodeId) || nodeId.StartsWith('$'))
            {
                throw Violation("marker 声明 node ID 必须非空且不以 $ 开头。");
            }

            declared.Add(nodeId);
        }

        // $plan 只允许唯一 marker，不允许同 item 的其他操作。
        var planOps = operations.Count(op => string.Equals(op.ItemId, "$plan", StringComparison.Ordinal));
        if (planOps != 1)
        {
            throw Violation("$plan item 只允许唯一 marker 操作。");
        }

        // 每个声明节点：恰好 1 个 $entity/set，恰好 21 个 set 字段，generation 锚一致。
        foreach (var nodeId in declared)
        {
            var nodeOps = operations.Where(op => string.Equals(op.ItemId, nodeId, StringComparison.Ordinal)).ToArray();
            var entityOps = nodeOps.Where(op => string.Equals(op.Field, "$entity", StringComparison.Ordinal)).ToArray();
            if (entityOps.Length != 1
                || !string.Equals(entityOps[0].Kind, "set", StringComparison.Ordinal)
                || entityOps[0].Value.ValueKind != System.Text.Json.JsonValueKind.Object
                || !entityOps[0].Value.TryGetProperty("state", out var state)
                || state.ValueKind != System.Text.Json.JsonValueKind.String
                || !string.Equals(state.GetString(), "active", StringComparison.Ordinal))
            {
                throw Violation($"声明节点 {nodeId} 必须恰好 1 个 $entity/set {{state:active}}。");
            }

            var fieldOps = nodeOps.Where(op => !string.Equals(op.Field, "$entity", StringComparison.Ordinal)).ToArray();
            if (fieldOps.Length != NodeFieldSet.Count
                || fieldOps.Any(op => !string.Equals(op.Kind, "set", StringComparison.Ordinal)))
            {
                throw Violation($"声明节点 {nodeId} 必须恰好 {NodeFieldSet.Count} 个 set 字段（实际 {fieldOps.Length} 个）。");
            }

            var fields = fieldOps.Select(op => op.Field).ToHashSet(StringComparer.Ordinal);
            if (!fields.SetEquals(NodeFieldSet))
            {
                var missing = NodeFieldSet.Where(field => !fields.Contains(field)).ToArray();
                var extra = fields.Where(field => !NodeFieldSet.Contains(field)).ToArray();
                throw Violation(
                    $"声明节点 {nodeId} 字段集必须精确为设计 31 的 20 字段 + plan_generation_id"
                    + $"（缺：{string.Join(",", missing)}；多余：{string.Join(",", extra)}）。");
            }

            var anchor = fieldOps.Single(op => string.Equals(op.Field, "plan_generation_id", StringComparison.Ordinal));
            if (anchor.Value.ValueKind != System.Text.Json.JsonValueKind.String
                || !string.Equals(anchor.Value.GetString(), generation, StringComparison.Ordinal))
            {
                throw Violation($"声明节点 {nodeId} 的 plan_generation_id 必须等于 marker generation。");
            }
        }

        // 未声明节点只允许 $entity/delete null；且 item ID 必须非空、不以 $ 开头。
        foreach (var group in operations.GroupBy(op => op.ItemId, StringComparer.Ordinal))
        {
            if (string.Equals(group.Key, "$plan", StringComparison.Ordinal) || declared.Contains(group.Key))
            {
                continue;
            }

            if (string.IsNullOrEmpty(group.Key) || group.Key.StartsWith('$'))
            {
                throw Violation($"未声明节点 item ID 不得为空或以 $ 开头：{group.Key}。");
            }

            foreach (var op in group)
            {
                if (!string.Equals(op.Field, "$entity", StringComparison.Ordinal)
                    || !string.Equals(op.Kind, "delete", StringComparison.Ordinal)
                    || op.Value.ValueKind != System.Text.Json.JsonValueKind.Null)
                {
                    throw Violation($"未声明节点 {group.Key} 只允许 $entity/delete null。");
                }
            }
        }

        return new ValidatedGenerationBatch(generation, declared.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    private static ReplicationV2ApplyException Violation(string message) =>
        new(ReplicationV2ApplyErrorCode.DomainInvariantViolation, message);
}

/// <summary>
/// CR-034 C：复制协议硬上限与本地 batch 预检的单一事实来源（避免魔数漂移）。
/// 年度导入在 clear 前显式调用；journal 在任何 INSERT 前防御性调用。
/// 失败抛 InvalidOperationException，调用方事务整体回滚。
/// </summary>
internal static class ReplicationV2Limits
{
    public const long MaxSegmentBytes = 16L * 1024 * 1024;
    public const long MaxValueBytes = 1L * 1024 * 1024;
    public const int MaxOperations = 10_000;

    public static void PreflightBatch(IReadOnlyList<ReplicationMutation> mutations)
    {
        if (mutations is null || mutations.Count == 0)
        {
            return;
        }

        if (mutations.Count > MaxOperations)
        {
            throw new InvalidOperationException(
                $"replication batch 操作数 {mutations.Count} 超上限 {MaxOperations}。");
        }

        foreach (var mutation in mutations)
        {
            var valueBytes = Encoding.UTF8.GetByteCount(mutation.Value.GetRawText());
            if (valueBytes > MaxValueBytes)
            {
                throw new InvalidOperationException(
                    $"value_json 超过 {MaxValueBytes / 1024 / 1024} MiB 上限"
                    + $"（{mutation.Table}/{mutation.ItemId}/{mutation.Field}，{valueBytes} 字节）。");
            }
        }

        var estimated = EstimateSegmentBytes(mutations);
        if (estimated > MaxSegmentBytes)
        {
            throw new InvalidOperationException(
                $"预计分段 {estimated} 字节超过 {MaxSegmentBytes / 1024 / 1024} MiB 上限。");
        }
    }

    /// <summary>
    /// CR-034 C：保守但有依据的 wire-size 估算。用 Utf8JsonWriter 把每个 mutation 的真实
    /// table/item/field/kind/value/created_at 写成协议 2.0 operation；ID/device/base 用合法
    /// 最大长度占位，序号/logical 用 long.MaxValue；再加完整 envelope/batches/hash 固定开销。
    /// 包含 JSON escaping 与 operation/envelope 开销，不只是一味求和 raw value 长度。
    /// </summary>
    public static long EstimateSegmentBytes(IReadOnlyList<ReplicationMutation> mutations)
    {
        var maxHex = new string('0', 32);
        var maxDevice = "pc-00000000";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("protocol_version", "2.0");
            writer.WriteString("device_id", maxDevice);
            writer.WriteString("endpoint_generation", maxHex);
            writer.WriteString("segment_id", maxHex);
            writer.WriteNumber("from_relay_seq", long.MaxValue);
            writer.WriteNumber("to_relay_seq", long.MaxValue);
            writer.WriteString("created_at", "2026-08-11T12:34:56.789+08:00");
            writer.WriteStartArray("batches");
            writer.WriteStartObject();
            writer.WriteString("batch_id", maxHex);
            writer.WriteNumber("op_count", mutations.Count);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteStartArray("operations");
            foreach (var mutation in mutations)
            {
                writer.WriteStartObject();
                writer.WriteNumber("relay_seq", long.MaxValue);
                writer.WriteString("op_id", maxHex);
                writer.WriteString("origin_device_id", maxDevice);
                writer.WriteNumber("origin_seq", long.MaxValue);
                writer.WriteString("batch_id", maxHex);
                writer.WriteString("tbl", mutation.Table);
                writer.WriteString("item_id", mutation.ItemId);
                writer.WriteString("field", mutation.Field);
                writer.WriteString("kind", mutation.Kind);
                writer.WritePropertyName("value_json");
                mutation.Value.WriteTo(writer);
                writer.WriteNumber("logical_version", long.MaxValue);
                writer.WriteString("base_op_id", maxHex);
                writer.WriteString("created_at", mutation.CreatedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("operations_sha256", new string('0', 64));
            writer.WriteEndObject();
        }

        return stream.Length;
    }
}

/// <summary>CR-032：协议 2.0 不可变分段的严格校验与规范哈希（设计 37 §3）。</summary>
internal static class ReplicationV2SegmentCodec
{
    private const int MaxKeyBytes = 128;

    private static readonly Regex Hex32 = new(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Hex64 = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DeviceIdPattern = new(@"\Apc-[a-z0-9]{8}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal)
    {
        "protocol_version", "device_id", "endpoint_generation", "segment_id",
        "from_relay_seq", "to_relay_seq", "created_at", "batches",
        "operations", "operations_sha256",
    };

    private static readonly HashSet<string> OperationProperties = new(StringComparer.Ordinal)
    {
        "relay_seq", "op_id", "origin_device_id", "origin_seq", "batch_id",
        "tbl", "item_id", "field", "kind", "value_json", "logical_version",
        "base_op_id", "created_at",
    };

    private static readonly HashSet<string> BatchProperties = new(StringComparer.Ordinal)
    {
        "batch_id", "op_count",
    };

    private static readonly HashSet<string> EventProperties = new(StringComparer.Ordinal)
    {
        "event_id", "at", "by_end", "action", "content",
    };

    private static readonly HashSet<string> MarkerValueProperties = new(StringComparer.Ordinal)
    {
        "plan_generation_id", "node_ids",
    };

    public static ValidatedV2Segment Validate(
        ReadOnlyMemory<byte> segmentUtf8,
        string expectedPeerId,
        string expectedEndpointGeneration,
        string expectedFileName,
        long peerFirstRelaySeq)
    {
        var bytes = segmentUtf8.Span;
        if (bytes.Length > ReplicationV2Limits.MaxSegmentBytes)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.LimitExceeded, "分段超过 16 MiB 上限。");
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "分段不是严格 UTF-8。");
        }

        using var document = ParseStrict(text);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "分段根必须是对象。");
        }

        var protocol = GetRootString(root, "protocol_version");
        if (!string.Equals(protocol, "2.0", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedProtocol, $"不支持的协议版本 '{protocol}'。");
        }

        var deviceId = GetRootString(root, "device_id");
        var generation = GetRootString(root, "endpoint_generation");
        var segmentId = GetRootString(root, "segment_id");
        var from = GetRootLong(root, "from_relay_seq");
        var to = GetRootLong(root, "to_relay_seq");
        var createdAt = GetRootString(root, "created_at");

        ValidateIdFormat(deviceId, DeviceIdPattern, "device_id");
        ValidateIdFormat(generation, Hex32, "endpoint_generation");
        ValidateIdFormat(segmentId, Hex32, "segment_id");
        ValidateTimestamp(createdAt, "created_at");
        if (from <= 0 || to <= 0 || to < from)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "relay 范围无效。");
        }

        if (!string.Equals(deviceId, expectedPeerId, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.PeerIdentityMismatch, "peer 身份不匹配。");
        }

        if (!string.Equals(generation, expectedEndpointGeneration, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.GenerationMismatch, "generation 不匹配。");
        }

        var expectedFile = $"{from:D20}-{to:D20}-{segmentId}.json";
        if (expectedFileName.IndexOfAny(['/', '\\']) >= 0
            || !string.Equals(expectedFileName, expectedFile, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.SegmentIdentityMismatch, "文件名与分段身份不一致。");
        }

        if (peerFirstRelaySeq <= 0 || peerFirstRelaySeq > from)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.SegmentIdentityMismatch, "peer head 与分段范围关系不可能。");
        }

        // 严格结构走查：重复/未知/大小写/特殊值形状。
        StrictWalk(text);

        var operations = ParseOperations(root, from, to);
        var batches = ParseBatches(root);
        ValidateBatchCompleteness(operations, batches);

        var sha256 = GetRootString(root, "operations_sha256");
        ValidateIdFormat(sha256, Hex64, "operations_sha256");
        var canonical = Encoding.UTF8.GetBytes(BuildCanonicalArrayBytes(operations));
        var actualHash = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
        if (!string.Equals(actualHash, sha256, StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.HashMismatch, "operations_sha256 不匹配。");
        }

        return new ValidatedV2Segment(
            deviceId,
            generation,
            segmentId,
            from,
            to,
            createdAt,
            batches,
            operations);
    }

    private static JsonDocument ParseStrict(string text)
    {
        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });
        }
        catch (JsonException)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "分段不是合法 JSON。");
        }
    }

    private static IReadOnlyList<ValidatedV2Operation> ParseOperations(JsonElement root, long from, long to)
    {
        if (!root.TryGetProperty("operations", out var operationsElement)
            || operationsElement.ValueKind != JsonValueKind.Array)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "operations 必须是数组。");
        }

        if (operationsElement.GetArrayLength() is 0 or > ReplicationV2Limits.MaxOperations)
        {
            throw new ReplicationV2ApplyException(
                operationsElement.GetArrayLength() == 0 ? ReplicationV2ApplyErrorCode.MalformedSegment : ReplicationV2ApplyErrorCode.LimitExceeded,
                "operations 数量超出 1..10000。");
        }

        if (to - from + 1 != operationsElement.GetArrayLength())
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "operations 数量与 relay 范围不符。");
        }

        var list = new List<ValidatedV2Operation>(operationsElement.GetArrayLength());
        var expectedRelay = from;
        foreach (var element in operationsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "operation 必须是对象。");
            }

            // 第二层：精确属性集与重复项（EnumerateObject 保留重复属性，能发现双写）。
            var properties = ReadExactObjectProperties(element, OperationProperties, "operation");

            var relaySeq = GetPropLong(properties, "relay_seq");
            if (relaySeq <= 0)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "wire relay_seq 必须大于 0。");
            }

            if (relaySeq != expectedRelay)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.MalformedSegment,
                    $"wire relay_seq 必须严格递增连续（期望 {expectedRelay}，实际 {relaySeq}）。");
            }

            expectedRelay++;

            var opId = GetPropString(properties, "op_id");
            var originDevice = GetPropString(properties, "origin_device_id");
            var originSeq = GetPropLong(properties, "origin_seq");
            var batchId = GetPropString(properties, "batch_id");
            var table = GetPropString(properties, "tbl");
            var itemId = GetPropString(properties, "item_id");
            var field = GetPropString(properties, "field");
            var kind = GetPropString(properties, "kind");
            var logicalVersion = GetPropLong(properties, "logical_version");
            var baseOpId = GetPropString(properties, "base_op_id");
            var opCreatedAt = GetPropString(properties, "created_at");
            var valueElement = properties["value_json"];

            ValidateIdFormat(opId, Hex32, "op_id");
            ValidateIdFormat(originDevice, DeviceIdPattern, "origin_device_id");
            ValidateIdFormat(batchId, Hex32, "batch_id");
            ValidateKeyLength(table, "tbl");
            ValidateKeyLength(itemId, "item_id");
            if (string.IsNullOrEmpty(itemId))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "item_id 不能为空。");
            }

            ValidateKeyLength(field, "field");
            ValidateKeyLength(kind, "kind");
            if (originSeq <= 0 || logicalVersion <= 0)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "origin_seq/logical_version 必须大于 0。");
            }

            if (baseOpId.Length > 0)
            {
                ValidateIdFormat(baseOpId, Hex32, "base_op_id");
            }

            ValidateTimestamp(opCreatedAt, "operation created_at");

            var valueBytes = (long)Encoding.UTF8.GetByteCount(valueElement.GetRawText());
            if (valueBytes > ReplicationV2Limits.MaxValueBytes)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.LimitExceeded, "value_json 超过 1 MiB。");
            }

            // CR-034：marker/普通代际锚允许放行，其余元组仍由 ValidateValueShape 严格拒绝。
            ValidateOperationTuple(table, itemId, field, kind, valueElement);

            if (string.Equals(table, "timeline", StringComparison.Ordinal))
            {
                // 时间线事件精确属性集：EnumerateObject 保留重复属性，重复/未知/不全都拒绝。
                var eventProps = ReadExactObjectProperties(valueElement, EventProperties, "timeline 事件", ReplicationV2ApplyErrorCode.UnsupportedOperation);
                if (!string.Equals(eventProps["event_id"].GetString(), opId, StringComparison.Ordinal))
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.UnsupportedOperation,
                        "timeline 事件 event_id 必须等于操作 op_id。");
                }
            }

            list.Add(new ValidatedV2Operation(
                relaySeq,
                opId,
                originDevice,
                originSeq,
                batchId,
                table,
                itemId,
                field,
                kind,
                valueElement.Clone(),
                logicalVersion,
                baseOpId,
                opCreatedAt));
        }

        return list;
    }

    private static IReadOnlyList<ValidatedV2Batch> ParseBatches(JsonElement root)
    {
        if (!root.TryGetProperty("batches", out var batchesElement)
            || batchesElement.ValueKind != JsonValueKind.Array)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "batches 必须是数组。");
        }

        var batches = new List<ValidatedV2Batch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in batchesElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "batch 必须是对象。");
            }

            var properties = ReadExactObjectProperties(element, BatchProperties, "batch");
            var batchId = GetPropString(properties, "batch_id");
            ValidateIdFormat(batchId, Hex32, "batch_id");
            if (!seen.Add(batchId))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.IncompleteBatch, "batch_id 重复声明。");
            }

            var opCount = GetPropLong(properties, "op_count");
            if (opCount <= 0)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.IncompleteBatch, "op_count 必须为正整数。");
            }

            batches.Add(new ValidatedV2Batch(batchId, (int)opCount));
        }

        return batches;
    }

    /// <summary>
    /// CR-034：按 (table,item_id,field,kind) 校验操作元组与值形状。
    /// marker 唯一合法元组是 progress_nodes/$plan/$generation/replace_generation；
    /// 普通代际锚只允许 progress_nodes/&lt;非$ id&gt;/plan_generation_id/set 的 32 位小写 hex 字符串。
    /// 其余元组（含 $generation 其他形式、locked*/sj_last_status、空/大写/短/number/null）一律拒绝。
    /// 校验必须发生在任何写门前。
    /// </summary>
    internal static void ValidateOperationTuple(
        string table,
        string itemId,
        string field,
        string kind,
        JsonElement value)
    {
        if (string.Equals(table, "progress_nodes", StringComparison.Ordinal)
            && string.Equals(itemId, "$plan", StringComparison.Ordinal))
        {
            if (!string.Equals(field, "$generation", StringComparison.Ordinal)
                || !string.Equals(kind, "replace_generation", StringComparison.Ordinal))
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.UnsupportedOperation,
                    "$plan 只允许 $generation/replace_generation marker。");
            }

            ValidateMarkerValue(value);
            return;
        }

        if (string.Equals(field, "plan_generation_id", StringComparison.Ordinal))
        {
            if (!string.Equals(table, "progress_nodes", StringComparison.Ordinal)
                || itemId.StartsWith('$')
                || !string.Equals(kind, "set", StringComparison.Ordinal)
                || value.ValueKind != JsonValueKind.String
                || !Hex32.IsMatch(value.GetString() ?? ""))
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.UnsupportedOperation,
                    "plan_generation_id 只允许 progress_nodes/<非$ id>/plan_generation_id/set 的 32 位小写 hex 字符串。");
            }

            return;
        }

        ValidateValueShape(table, field, kind, value);
    }

    /// <summary>CR-034：marker value 精确校验。恰有两个大小写精确属性；generation 32 位小写 hex；
    /// node_ids 为字符串数组（可空），每项非空、UTF-8 ≤ 128 字节、不以 $ 开头、不得重复。接收不要求排序。</summary>
    private static void ValidateMarkerValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "generation marker 值必须是对象。");
        }

        var properties = ReadExactObjectProperties(
            value,
            MarkerValueProperties,
            "generation marker",
            ReplicationV2ApplyErrorCode.UnsupportedOperation);

        var generation = properties["plan_generation_id"];
        if (generation.ValueKind != JsonValueKind.String
            || !Hex32.IsMatch(generation.GetString() ?? ""))
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                "marker plan_generation_id 必须是 32 位小写 hex 字符串。");
        }

        var nodeIds = properties["node_ids"];
        if (nodeIds.ValueKind != JsonValueKind.Array)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "marker node_ids 必须是数组。");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in nodeIds.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "marker node_ids 每项必须是字符串。");
            }

            var id = element.GetString() ?? "";
            if (string.IsNullOrEmpty(id)
                || id.StartsWith('$')
                || Encoding.UTF8.GetByteCount(id) > MaxKeyBytes
                || !seen.Add(id))
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.UnsupportedOperation,
                    "marker node_ids 每项必须非空、不以 $ 开头、UTF-8 不超 128 字节且不得重复。");
            }
        }
    }

    /// <summary>§3.6：按 (table,field,kind) 校验操作元组与值形状。CR-033 恢复路径复用。</summary>
    internal static void ValidateValueShape(string table, string field, string kind, JsonElement value)
    {
        if (string.Equals(table, "timeline", StringComparison.Ordinal))
        {
            if (!string.Equals(field, "$event", StringComparison.Ordinal) || !string.Equals(kind, "append", StringComparison.Ordinal))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "timeline 只允许 $event/append。");
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "timeline 事件值必须是对象。");
            }

            return;
        }

        if (table is not ("items" or "recurrences" or "progress_nodes" or "daily_logs"))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"不支持的复制表 '{table}'。");
        }

        if (string.Equals(field, "$entity", StringComparison.Ordinal))
        {
            if (string.Equals(kind, "delete", StringComparison.Ordinal))
            {
                if (value.ValueKind != JsonValueKind.Null)
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "$entity/delete 的值必须是 null。");
                }

                return;
            }

            if (string.Equals(kind, "set", StringComparison.Ordinal))
            {
                if (value.ValueKind != JsonValueKind.Object
                    || value.EnumerateObject().Count() != 1
                    || !value.TryGetProperty("state", out var state)
                    || state.ValueKind != JsonValueKind.String
                    || !string.Equals(state.GetString(), "active", StringComparison.Ordinal))
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "$entity/set 的值必须是 {\"state\":\"active\"}。");
                }

                return;
            }

            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "$entity 只允许 set/delete。");
        }

        if (string.Equals(field, "$event", StringComparison.Ordinal)
            || string.Equals(field, "$generation", StringComparison.Ordinal)
            || string.Equals(kind, "append", StringComparison.Ordinal)
            || string.Equals(kind, "replace_generation", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"非法元组 {table}/{field}/{kind}。");
        }

        if (string.Equals(field, "plan_generation_id", StringComparison.Ordinal)
            || string.Equals(field, "updated_at", StringComparison.Ordinal)
            || field.EndsWith("_updated_at", StringComparison.Ordinal)
            || string.Equals(field, "sync_rev", StringComparison.Ordinal)
            || string.Equals(field, "sj_last_status", StringComparison.Ordinal)
            || string.Equals(field, "locked", StringComparison.Ordinal)
            || string.Equals(field, "locked_at", StringComparison.Ordinal)
            || string.Equals(field, "locked_by", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"本地/派生字段 '{field}' 不可接收。");
        }

        if (!string.Equals(kind, "set", StringComparison.Ordinal))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"普通字段只允许 set（实际 {kind}）。");
        }

        try
        {
            ReplicationSurface.ValidateField(table, field);
        }
        catch (ArgumentException exception)
        {
            throw new ReplicationV2ApplyException(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                exception.Message);
        }
        ValidateValueType(table, field, value);
    }

    private static void ValidateValueType(string table, string field, JsonElement value)
    {
        if (ReplicationSurface.IsJsonTextColumn(table, field))
        {
            // 结构化 JSON 文本列：接受任意合法 JSON 值，紧凑存储、不双重编码。
            return;
        }

        switch (field)
        {
            case "needs_report":
            case "is_summary":
            case "is_leaf":
            case "enabled":
            case "lead_days":
            case "pending_decision":
            case "archived":
            case "created_at_ms":
            case "updated_at_ms":
            case "status_updated_at_ms":
            case "due_updated_at_ms":
            case "remind_updated_at_ms":
            case "closed_at_ms":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _))
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"字段 {field} 需要整数 JSON 值。");
                }

                return;
            case "src_mtime":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var d) || !double.IsFinite(d))
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "src_mtime 需要有限实数。");
                }

                return;
            default:
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"字段 {field} 需要 JSON 字符串。");
                }

                return;
        }
    }

    /// <summary>
    /// 严格结构走查（第一层）：只校验 root、batch、operation 对象的未知/重复/大小写属性。
    /// value_json 的值整体 Skip，精确形状由 ParseOperations/ValidateValueShape 在
    /// JsonElement 层做 EnumerateObject 校验，不依赖属性顺序。
    /// </summary>
    private static void StrictWalk(string text)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64,
        });

        var frames = new Stack<Frame>();
        string? lastProperty = null;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    HashSet<string>? objectAllowed;
                    if (frames.Count == 0)
                    {
                        objectAllowed = RootProperties;
                    }
                    else
                    {
                        var parent = frames.Peek();
                        objectAllowed = parent.ArrayChildAllowed;
                    }

                    frames.Push(new Frame(objectAllowed, null));
                    break;
                case JsonTokenType.EndObject:
                    frames.Pop();
                    break;
                case JsonTokenType.StartArray:
                    frames.Push(new Frame(
                        null,
                        arrayChildAllowed: lastProperty switch
                        {
                            "operations" => OperationProperties,
                            "batches" => BatchProperties,
                            _ => null,
                        }));
                    break;
                case JsonTokenType.EndArray:
                    frames.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var name = reader.GetString();
                    if (name is null)
                    {
                        throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "属性名无效。");
                    }

                    var top = frames.Peek();
                    if (top.Allowed is not null)
                    {
                        if (!top.Seen.Add(name) || !top.Allowed.Contains(name))
                        {
                            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"重复或未知属性 '{name}'。");
                        }
                    }

                    lastProperty = name;
                    if (top.IsOperation && name == "value_json")
                    {
                        // 值整体跳过：第一层不解析嵌套内容（Utf8JsonReader 按值传递会留下副本推进的假象）。
                        if (!reader.Read())
                        {
                            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "value_json 缺少值。");
                        }

                        reader.Skip();
                        break;
                    }

                    break;
            }
        }
    }

    /// <summary>§3.4：每个声明的 batch 计数精确、操作在分段内连续、且每个操作恰属一个已声明 batch。</summary>
    private static void ValidateBatchCompleteness(
        IReadOnlyList<ValidatedV2Operation> operations,
        IReadOnlyList<ValidatedV2Batch> batches)
    {
        var declared = batches.Select(batch => batch.BatchId).ToHashSet(StringComparer.Ordinal);
        var positions = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < operations.Count; index++)
        {
            var batchId = operations[index].BatchId;
            if (!declared.Contains(batchId))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.IncompleteBatch, $"未声明的 batch：{batchId}");
            }

            if (!positions.TryGetValue(batchId, out var list))
            {
                list = [];
                positions.Add(batchId, list);
            }

            list.Add(index);
        }

        foreach (var batch in batches)
        {
            if (!positions.TryGetValue(batch.BatchId, out var list) || list.Count != batch.OpCount)
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.IncompleteBatch,
                    $"batch {batch.BatchId} 声明 {batch.OpCount} 个操作，实际 {list?.Count ?? 0} 个。");
            }

            for (var index = 1; index < list.Count; index++)
            {
                if (list[index] != list[index - 1] + 1)
                {
                    throw new ReplicationV2ApplyException(
                        ReplicationV2ApplyErrorCode.IncompleteBatch,
                        $"batch {batch.BatchId} 的操作在分段内不连续。");
                }
            }
        }
    }

    private static string BuildCanonicalArrayBytes(IReadOnlyList<ValidatedV2Operation> operations)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var operation in operations.OrderBy(op => op.RelaySeq))
            {
                writer.WriteStartObject();
                writer.WriteNumber("relay_seq", operation.RelaySeq);
                writer.WriteString("op_id", operation.OpId);
                writer.WriteString("origin_device_id", operation.OriginDeviceId);
                writer.WriteNumber("origin_seq", operation.OriginSeq);
                writer.WriteString("batch_id", operation.BatchId);
                writer.WriteString("tbl", operation.Table);
                writer.WriteString("item_id", operation.ItemId);
                writer.WriteString("field", operation.Field);
                writer.WriteString("kind", operation.Kind);
                writer.WritePropertyName("value_json");
                operation.Value.WriteTo(writer);
                writer.WriteNumber("logical_version", operation.LogicalVersion);
                writer.WriteString("base_op_id", operation.BaseOpId);
                writer.WriteString("created_at", operation.CreatedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string GetRootString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"根属性 {name} 缺失或类型错误。");
        }

        return value.GetString()!;
    }

    private static long GetRootLong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var parsed)
            || parsed < 0)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"根属性 {name} 缺失或类型错误。");
        }

        return parsed;
    }

    /// <summary>精确属性集读取：EnumerateObject 保留重复属性，重复/未知/大小写错误直接拒绝。</summary>
    private static Dictionary<string, JsonElement> ReadExactObjectProperties(
        JsonElement element,
        HashSet<string> allowed,
        string label,
        ReplicationV2ApplyErrorCode code = ReplicationV2ApplyErrorCode.MalformedSegment)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !result.TryAdd(property.Name, property.Value))
            {
                throw new ReplicationV2ApplyException(code, $"{label} 重复或未知属性 '{property.Name}'。");
            }
        }

        if (result.Count != allowed.Count)
        {
            var missing = allowed.Where(name => !result.ContainsKey(name)).ToArray();
            throw new ReplicationV2ApplyException(code, $"{label} 缺少属性：{string.Join(",", missing)}。");
        }

        return result;
    }

    private static string GetPropString(IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        var value = properties[name];
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"operation 属性 {name} 类型错误。");
        }

        return value.GetString()!;
    }

    private static long GetPropLong(IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        var value = properties[name];
        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var parsed)
            || parsed < 0)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"operation 属性 {name} 类型错误。");
        }

        return parsed;
    }

    private static void ValidateIdFormat(string value, Regex pattern, string what)
    {
        if (string.IsNullOrEmpty(value) || !pattern.IsMatch(value) || Encoding.UTF8.GetByteCount(value) > MaxKeyBytes)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"{what} 格式无效。");
        }
    }

    private static void ValidateKeyLength(string value, string what)
    {
        if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) > MaxKeyBytes)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"{what} 长度无效。");
        }
    }

    private static void ValidateTimestamp(string value, string what)
    {
        if (!DateTimeOffset.TryParseExact(
                value,
                "yyyy-MM-ddTHH:mm:ss.fffzzz",
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out _))
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"{what} 时间格式无效。");
        }
    }

    private sealed class Frame
    {
        public Frame(HashSet<string>? allowed, HashSet<string>? arrayChildAllowed)
        {
            Allowed = allowed;
            ArrayChildAllowed = arrayChildAllowed;
        }

        public HashSet<string>? Allowed { get; }

        public HashSet<string>? ArrayChildAllowed { get; }

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public bool IsOperation => Allowed is not null && ReferenceEquals(Allowed, OperationProperties);

        public bool IsBatch => Allowed is not null && ReferenceEquals(Allowed, BatchProperties);
    }
}
