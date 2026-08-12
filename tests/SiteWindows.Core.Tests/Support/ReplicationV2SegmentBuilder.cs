using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests.Support;

/// <summary>
/// CR-032：构造合法协议 2.0 分段字节。规范哈希按 设计37 §3.5 的冻结属性顺序独立重建；
/// 测试另有逐字字面量用例交叉验证，防止生成器与产品共享同一 bug。
/// </summary>
internal static class ReplicationV2SegmentBuilder
{
    public sealed record BuildOp(
        string OpId,
        string OriginDeviceId,
        long OriginSeq,
        string BatchId,
        string Table,
        string ItemId,
        string Field,
        string Kind,
        string ValueJson,
        long LogicalVersion,
        string BaseOpId,
        string CreatedAt);

    public static string DeviceId { get; } = "pc-abcdefgh";

    public static string Generation { get; } = "a0000000000000000000000000000001";

    public static string SegmentId { get; } = "b0000000000000000000000000000002";

    public static string NewOpId() => Guid.NewGuid().ToString("N");

    public static string NewBatchId() => Guid.NewGuid().ToString("N");

    public static string Timestamp(string value = "2026-08-11T12:34:56.789+08:00") => value;

    public static byte[] BuildSegment(
        IReadOnlyList<BuildOp> operations,
        long fromRelaySeq = 1,
        string? segmentId = null,
        string? deviceId = null,
        string? generation = null)
    {
        var sorted = operations
            .Select((op, index) => (Op: AutoOriginSeq(op, index), Relay: fromRelaySeq + index))
            .ToArray();
        var canonical = CanonicalArrayBytes(sorted);
        var sha256 = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
        var toRelay = fromRelaySeq + operations.Count - 1;
        var batches = operations
            .GroupBy(op => op.BatchId, StringComparer.Ordinal)
            .Select(group => new { batch_id = group.Key, op_count = group.Count() })
            .ToArray();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("protocol_version", "2.0");
            writer.WriteString("device_id", deviceId ?? DeviceId);
            writer.WriteString("endpoint_generation", generation ?? Generation);
            writer.WriteString("segment_id", segmentId ?? SegmentId);
            writer.WriteNumber("from_relay_seq", fromRelaySeq);
            writer.WriteNumber("to_relay_seq", toRelay);
            writer.WriteString("created_at", "2026-08-11T12:34:56.789+08:00");
            writer.WriteStartArray("batches");
            foreach (var batch in batches)
            {
                writer.WriteStartObject();
                writer.WriteString("batch_id", batch.batch_id);
                writer.WriteNumber("op_count", batch.op_count);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("operations");
            foreach (var item in sorted)
            {
                writer.WriteStartObject();
                writer.WriteNumber("relay_seq", item.Relay);
                writer.WriteString("op_id", item.Op.OpId);
                writer.WriteString("origin_device_id", item.Op.OriginDeviceId);
                writer.WriteNumber("origin_seq", item.Op.OriginSeq);
                writer.WriteString("batch_id", item.Op.BatchId);
                writer.WriteString("tbl", item.Op.Table);
                writer.WriteString("item_id", item.Op.ItemId);
                writer.WriteString("field", item.Op.Field);
                writer.WriteString("kind", item.Op.Kind);
                writer.WritePropertyName("value_json");
                using (var value = JsonDocument.Parse(item.Op.ValueJson))
                {
                    value.RootElement.WriteTo(writer);
                }

                writer.WriteNumber("logical_version", item.Op.LogicalVersion);
                writer.WriteString("base_op_id", item.Op.BaseOpId);
                writer.WriteString("created_at", item.Op.CreatedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("operations_sha256", sha256);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    public static string BuildSegmentFileName(byte[] segment)
    {
        using var document = JsonDocument.Parse(segment);
        var root = document.RootElement;
        var from = root.GetProperty("from_relay_seq").GetInt64();
        var to = root.GetProperty("to_relay_seq").GetInt64();
        var id = root.GetProperty("segment_id").GetString()!;
        return $"{from:D20}-{to:D20}-{id}.json";
    }

    public static string SegmentAsJson(byte[] segment) => Encoding.UTF8.GetString(segment);

    /// <summary>逐字规范哈希（设计37 §3.5 样例）的独立重建。</summary>
    public static string LiteralSampleHash() =>
        "67152455a01c017bc303bca34d2c8f4690273f4b783288d63b9bc5d5bd1229a1";

    public static string LiteralSampleBytes() =>
        "[{\"relay_seq\":1,\"op_id\":\"11111111111111111111111111111111\",\"origin_device_id\":\"pc-aaaaaaaa\",\"origin_seq\":1,\"batch_id\":\"22222222222222222222222222222222\",\"tbl\":\"items\",\"item_id\":\"item-1\",\"field\":\"owner\",\"kind\":\"set\",\"value_json\":\"\\u5F20\\u4E09\",\"logical_version\":1,\"base_op_id\":\"\",\"created_at\":\"2026-08-11T12:34:56.789\\u002B08:00\"}]";

    private static byte[] CanonicalArrayBytes(IReadOnlyList<(BuildOp Op, long Relay)> sorted)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var item in sorted)
            {
                writer.WriteStartObject();
                writer.WriteNumber("relay_seq", item.Relay);
                writer.WriteString("op_id", item.Op.OpId);
                writer.WriteString("origin_device_id", item.Op.OriginDeviceId);
                writer.WriteNumber("origin_seq", item.Op.OriginSeq);
                writer.WriteString("batch_id", item.Op.BatchId);
                writer.WriteString("tbl", item.Op.Table);
                writer.WriteString("item_id", item.Op.ItemId);
                writer.WriteString("field", item.Op.Field);
                writer.WriteString("kind", item.Op.Kind);
                writer.WritePropertyName("value_json");
                using (var value = JsonDocument.Parse(item.Op.ValueJson))
                {
                    value.RootElement.WriteTo(writer);
                }

                writer.WriteNumber("logical_version", item.Op.LogicalVersion);
                writer.WriteString("base_op_id", item.Op.BaseOpId);
                writer.WriteString("created_at", item.Op.CreatedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return stream.ToArray();
    }

    private static BuildOp AutoOriginSeq(BuildOp op, int index) =>
        op.OriginSeq > 0 ? op : op with { OriginSeq = index + 1 };

    private static string OpId(int n) => $"0000000000000000000000000000{n:D4}";

    /// <summary>常见构造：单操作 set 段。originSeq=0 时按段内位置自动分配 1..n。</summary>
    public static BuildOp SetOp(
        string opId,
        string table,
        string itemId,
        string field,
        string valueJson,
        long logicalVersion = 1,
        string baseOpId = "",
        long originSeq = 0,
        string batchId = "",
        string createdAt = "2026-08-11T12:34:56.789+08:00",
        string kind = "set") =>
        new(opId, DeviceId, originSeq, string.IsNullOrEmpty(batchId) ? opId : batchId, table, itemId, field, kind, valueJson, logicalVersion, baseOpId, createdAt);

    public static BuildOp EntitySetOp(string table, string itemId, long logicalVersion = 1, string baseOpId = "") =>
        SetOp(NewOpId(), table, itemId, "$entity", """{"state":"active"}""", logicalVersion, baseOpId);

    public static BuildOp EntityDeleteOp(string table, string itemId, long logicalVersion = 1, string baseOpId = "") =>
        new(NewOpId(), DeviceId, 0, NewBatchId(), table, itemId, "$entity", "delete", "null", logicalVersion, baseOpId, "2026-08-11T12:34:56.789+08:00");

    /// <summary>CR-034：构造代际 marker 操作（progress_nodes/$plan/$generation/replace_generation）。</summary>
    public static BuildOp MarkerOp(
        string generation,
        IReadOnlyList<string> nodeIds,
        string? opId = null,
        long logicalVersion = 1,
        string baseOpId = "",
        string? batchId = null,
        string createdAt = "2026-08-11T12:34:56.789+08:00",
        string? deviceId = null) =>
        new(
            opId ?? NewOpId(),
            deviceId ?? DeviceId,
            0,
            batchId ?? NewBatchId(),
            "progress_nodes",
            "$plan",
            "$generation",
            "replace_generation",
            $$"""{"plan_generation_id":"{{generation}}","node_ids":{{JsonSerializer.Serialize(nodeIds)}}}""",
            logicalVersion,
            baseOpId,
            createdAt);

    /// <summary>CR-034：普通代际锚 progress_nodes/&lt;非$ id&gt;/plan_generation_id/set。</summary>
    public static BuildOp GenerationAnchorOp(
        string nodeId,
        string generation,
        string? opId = null,
        long logicalVersion = 1,
        string baseOpId = "",
        string? batchId = null,
        string createdAt = "2026-08-11T12:34:56.789+08:00") =>
        SetOp(
            opId ?? NewOpId(),
            "progress_nodes",
            nodeId,
            "plan_generation_id",
            JsonSerializer.Serialize(generation),
            logicalVersion,
            baseOpId,
            batchId: batchId ?? NewBatchId(),
            createdAt: createdAt);

    /// <summary>CR-034：设计 31 §5.3 原 20 个进度节点物理复制字段。</summary>
    public static readonly string[] AllNodeFields =
    {
        "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary", "is_leaf",
        "status", "planned_start", "target_finish", "latest_progress", "actual_finish_date",
        "delay_reason", "impact_assessment", "recovery_action", "delay_note", "needs_report",
        "gantt", "source",
    };

    /// <summary>CR-034：设计 31 §5.3 原 20 字段 + plan_generation_id，共 21 个。</summary>
    public static readonly string[] AllNodeFieldsWithGeneration =
        AllNodeFields.Append("plan_generation_id").ToArray();

    public static string NodeFieldValue(string field) => field switch
    {
        "is_summary" or "is_leaf" or "needs_report" => "0",
        "gantt" or "source" => "{}",
        _ => "\"\"",
    };

    /// <summary>CR-034 D-2：每个字段可区分的样本值（证明 21 字段按各自 op 落库，不靠空串糊弄）。
    /// suffix 用于区分同字段的不同代际样本（二代覆盖一代）。</summary>
    public static string NodeFieldSampleValue(string field, string suffix = "") => field switch
    {
        "is_summary" or "is_leaf" or "needs_report" => suffix.Length == 0 ? "1" : "2",
        "gantt" or "source" => $$"""{"sample":"{{field}}{{suffix}}"}""",
        _ => JsonSerializer.Serialize(field + "-值" + suffix),
    };

    /// <summary>CR-034：构造完整合法 replacement batch 的 BuildOp 列表：1 marker + N*(1 $entity + 21 字段)。
    /// markerBaseOpId 只赋给 marker（二代后继的 base 链）；nodeFieldValue 覆盖 20 普通字段的样本值。</summary>
    public static IReadOnlyList<BuildOp> ReplacementBatchOps(
        string generation,
        IReadOnlyList<string> nodeIds,
        string? batchId = null,
        long logicalVersion = 1,
        string createdAt = "2026-08-11T12:34:56.789+08:00",
        string? deviceId = null,
        IReadOnlyList<string>? extraDeleteNodes = null,
        string markerBaseOpId = "",
        Func<string, string>? nodeFieldValue = null)
    {
        var batch = batchId ?? NewBatchId();
        var origin = deviceId ?? DeviceId;
        var valueFor = nodeFieldValue ?? NodeFieldValue;
        var ops = new List<BuildOp>
        {
            MarkerOp(generation, nodeIds, batchId: batch, logicalVersion: logicalVersion, createdAt: createdAt, deviceId: origin, baseOpId: markerBaseOpId),
        };
        foreach (var nodeId in nodeIds)
        {
            ops.Add(new BuildOp(
                NewOpId(), origin, 0, batch, "progress_nodes", nodeId, "$entity", "set",
                """{"state":"active"}""", logicalVersion, "", createdAt));
            ops.Add(new BuildOp(
                NewOpId(), origin, 0, batch, "progress_nodes", nodeId, "plan_generation_id", "set",
                JsonSerializer.Serialize(generation), logicalVersion, "", createdAt));
            foreach (var field in AllNodeFields)
            {
                ops.Add(new BuildOp(
                    NewOpId(), origin, 0, batch, "progress_nodes", nodeId, field, "set",
                    valueFor(field), logicalVersion, "", createdAt));
            }
        }

        foreach (var nodeId in extraDeleteNodes ?? [])
        {
            ops.Add(new BuildOp(
                NewOpId(), origin, 0, batch, "progress_nodes", nodeId, "$entity", "delete",
                "null", logicalVersion, "", createdAt));
        }

        return ops;
    }

    /// <summary>CR-034：把 BuildOp 转成 product 侧 ValidatedV2Operation（供 batch helper 测试）。</summary>
    public static ValidatedV2Operation Validated(BuildOp op, long relaySeq) => new(
        relaySeq,
        op.OpId,
        op.OriginDeviceId,
        op.OriginSeq,
        op.BatchId,
        op.Table,
        op.ItemId,
        op.Field,
        op.Kind,
        JsonDocument.Parse(op.ValueJson).RootElement.Clone(),
        op.LogicalVersion,
        op.BaseOpId,
        op.CreatedAt);

    public static BuildOp TimelineAppendOp(string itemId, string opId, string content = "事件", long originSeq = 0) =>
        new(
            opId,
            DeviceId,
            originSeq,
            opId,
            "timeline",
            itemId,
            "$event",
            "append",
            $$"""{"event_id":"{{opId}}","at":"2026-08-11T12:34:56.789+08:00","by_end":"pc-abcdefgh","action":"note","content":"{{content}}"}""",
            1,
            "",
            "2026-08-11T12:34:56.789+08:00");

    public static ReplicationV2ApplyRequest Request(byte[] segment, long peerFirstRelaySeq = 1) =>
        new(
            DeviceId,
            Generation,
            BuildSegmentFileName(segment),
            peerFirstRelaySeq,
            segment,
            DateTimeOffset.Parse("2026-08-11T13:00:00+08:00"));
}
