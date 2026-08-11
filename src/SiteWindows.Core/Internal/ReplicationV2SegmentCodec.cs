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

/// <summary>CR-032：协议 2.0 不可变分段的严格校验与规范哈希（设计 37 §3）。</summary>
internal static class ReplicationV2SegmentCodec
{
    private const long MaxSegmentBytes = 16L * 1024 * 1024;
    private const long MaxValueBytes = 1L * 1024 * 1024;
    private const int MaxOperations = 10_000;
    private const int MaxKeyBytes = 128;

    private static readonly Regex Hex32 = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DeviceIdPattern = new("^pc-[a-z0-9]{8}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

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

    public static ValidatedV2Segment Validate(
        ReadOnlyMemory<byte> segmentUtf8,
        string expectedPeerId,
        string expectedEndpointGeneration,
        string expectedFileName,
        long peerFirstRelaySeq)
    {
        var bytes = segmentUtf8.Span;
        if (bytes.Length > MaxSegmentBytes)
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

        if (operationsElement.GetArrayLength() is 0 or > MaxOperations)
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

            var relaySeq = GetOpLong(element, "relay_seq");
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

            var opId = GetOpString(element, "op_id");
            var originDevice = GetOpString(element, "origin_device_id");
            var originSeq = GetOpLong(element, "origin_seq");
            var batchId = GetOpString(element, "batch_id");
            var table = GetOpString(element, "tbl");
            var itemId = GetOpString(element, "item_id");
            var field = GetOpString(element, "field");
            var kind = GetOpString(element, "kind");
            var logicalVersion = GetOpLong(element, "logical_version");
            var baseOpId = GetOpString(element, "base_op_id");
            var opCreatedAt = GetOpString(element, "created_at");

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

            if (!element.TryGetProperty("value_json", out var valueElement))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "operation 缺少 value_json。");
            }

            var valueBytes = valueElement.GetRawText().Length * 2;
            if (valueBytes > MaxValueBytes)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.LimitExceeded, "value_json 超过 1 MiB。");
            }

            ValidateValueShape(table, field, kind, valueElement);

            if (string.Equals(table, "timeline", StringComparison.Ordinal)
                && (!valueElement.TryGetProperty("event_id", out var eventIdProperty)
                    || eventIdProperty.ValueKind != JsonValueKind.String
                    || !string.Equals(eventIdProperty.GetString(), opId, StringComparison.Ordinal)))
            {
                throw new ReplicationV2ApplyException(
                    ReplicationV2ApplyErrorCode.UnsupportedOperation,
                    "timeline 事件 event_id 必须等于操作 op_id。");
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

            var batchId = GetOpString(element, "batch_id");
            ValidateIdFormat(batchId, Hex32, "batch_id");
            if (!seen.Add(batchId))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.IncompleteBatch, "batch_id 重复声明。");
            }

            var opCount = GetOpLong(element, "op_count");
            if (opCount <= 0)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.IncompleteBatch, "op_count 必须为正整数。");
            }

            batches.Add(new ValidatedV2Batch(batchId, (int)opCount));
        }

        return batches;
    }

    /// <summary>§3.6：按 (table,field,kind) 校验操作元组与值形状。</summary>
    private static void ValidateValueShape(string table, string field, string kind, JsonElement value)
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

        ReplicationSurface.ValidateField(table, field);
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
    /// 严格结构走查：按冻结对象层级拒绝重复/未知/大小写错误的属性，
    /// 并对 value_json 的 $entity/set、$entity/delete、timeline 事件做精确形状校验。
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
        string? opTable = null;
        string? opField = null;
        string? opKind = null;
        string? lastProperty = null;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    frames.Push(new Frame(RoleForObject(frames, opTable, opField, opKind)));
                    break;
                case JsonTokenType.EndObject:
                    if (frames.Peek().IsOperation)
                    {
                        opTable = null;
                        opField = null;
                        opKind = null;
                    }

                    frames.Pop();
                    break;
                case JsonTokenType.StartArray:
                    frames.Push(new Frame(null));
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
                        // value_json 的值按操作上下文做精确形状校验，然后跳过其余嵌套。
                        if (!reader.Read())
                        {
                            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, "value_json 缺少值。");
                        }

                        if (opField == "$entity" && opKind == "set")
                        {
                            ValidateExactObject(reader, "state", requireStateActive: true);
                        }
                        else if (opTable == "timeline" && opField == "$event" && opKind == "append")
                        {
                            ValidateExactObject(reader, EventProperties);
                        }
                        else if (opField == "$entity" && opKind == "delete")
                        {
                            if (reader.TokenType != JsonTokenType.Null)
                            {
                                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "$entity/delete 的值必须是 null。");
                            }
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;
                    }

                    break;
                case JsonTokenType.String:
                    if (frames.Peek().IsOperation && !string.Equals(lastProperty, "value_json", StringComparison.Ordinal))
                    {
                        if (string.Equals(lastProperty, "tbl", StringComparison.Ordinal)) opTable = reader.GetString();
                        else if (string.Equals(lastProperty, "field", StringComparison.Ordinal)) opField = reader.GetString();
                        else if (string.Equals(lastProperty, "kind", StringComparison.Ordinal)) opKind = reader.GetString();
                    }

                    break;
            }
        }

        return;

        HashSet<string>? RoleForObject(Stack<Frame> stack, string? tbl, string? fld, string? knd)
        {
            var parent = stack.Count == 0 ? null : stack.Peek();
            if (parent is null)
            {
                return RootProperties;
            }

            if (parent.IsOperation)
            {
                return OperationProperties;
            }

            if (parent.IsBatch)
            {
                return BatchProperties;
            }

            return null;
        }
    }

    /// <summary>消费一个必须精确匹配 allowed 属性集合的对象；可选要求 state=="active"。</summary>
    private static void ValidateExactObject(Utf8JsonReader reader, string singleProperty, bool requireStateActive)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "值必须是对象。");
        }

        var seen = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName
                || !string.Equals(reader.GetString(), singleProperty, StringComparison.Ordinal)
                || seen)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"对象必须恰好含 '{singleProperty}'。");
            }

            seen = true;
            reader.Read();
            if (requireStateActive
                && (reader.TokenType != JsonTokenType.String || !string.Equals(reader.GetString(), "active", StringComparison.Ordinal)))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "state 必须为 \"active\"。");
            }

            reader.Skip();
        }

        if (!seen)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "对象缺少属性。");
        }
    }

    private static void ValidateExactObject(Utf8JsonReader reader, HashSet<string> allowed)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "事件值必须是对象。");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "事件对象属性无效。");
            }

            var name = reader.GetString()!;
            if (!allowed.Contains(name) || !seen.Add(name))
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"事件对象属性 '{name}' 重复或未知。");
            }

            reader.Read();
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, $"事件属性 {name} 必须是字符串。");
            }

            reader.Skip();
        }

        if (seen.Count != allowed.Count)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.UnsupportedOperation, "事件对象属性不全。");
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

    private static string GetOpString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"operation 属性 {name} 缺失或类型错误。");
        }

        return value.GetString()!;
    }

    private static long GetOpLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var parsed)
            || parsed < 0)
        {
            throw new ReplicationV2ApplyException(ReplicationV2ApplyErrorCode.MalformedSegment, $"operation 属性 {name} 缺失或类型错误。");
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
        public Frame(HashSet<string>? allowed)
        {
            Allowed = allowed;
        }

        public HashSet<string>? Allowed { get; }

        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public bool IsOperation => Allowed is not null && ReferenceEquals(Allowed, OperationProperties);

        public bool IsBatch => Allowed is not null && ReferenceEquals(Allowed, BatchProperties);
    }
}
