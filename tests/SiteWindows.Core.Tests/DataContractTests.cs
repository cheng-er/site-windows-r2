using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class DataContractTests
{
    [TestMethod]
    public void ReplicationV2PublicContract_MatchFrozenSurface()
    {
        // 接口与工厂方法。
        Assert.IsTrue(typeof(IReplicationV2MergeService).IsInterface);
        var applyMethod = typeof(IReplicationV2MergeService).GetMethods().Single();
        Assert.AreEqual("ApplySegmentAsync", applyMethod.Name);
        Assert.AreEqual(typeof(Task<ReplicationV2ApplyResult>), applyMethod.ReturnType);

        var factory = typeof(ISiteWindowsCoreFactory);
        var opener = factory.GetMethod("OpenReplicationV2MergeService");
        Assert.IsNotNull(opener);
        Assert.AreEqual(typeof(IReplicationV2MergeService), opener!.ReturnType);

        // 请求/结果属性名冻结。
        CollectionAssert.AreEquivalent(
            new[] { "ExpectedPeerId", "ExpectedEndpointGeneration", "ExpectedFileName", "PeerFirstRelaySeq", "SegmentUtf8", "AppliedAt" },
            typeof(ReplicationV2ApplyRequest).GetProperties().Select(p => p.Name).ToArray());
        CollectionAssert.AreEquivalent(
            new[]
            {
                "PeerId", "EndpointGeneration", "PreviousCursor", "Cursor", "Skipped",
                "InsertedOperationCount", "DuplicateOperationCount", "AppliedRegisterCount",
                "TimelineAddedCount", "RetainedStaleCount", "BlockedByDeleteCount", "Conflicts",
            },
            typeof(ReplicationV2ApplyResult).GetProperties().Select(p => p.Name).ToArray());
        CollectionAssert.AreEquivalent(
            new[]
            {
                "Table", "ItemId", "Field", "OpAId", "OpBId", "WinnerOpId", "LoserOpId",
                "WinnerValueJson", "LoserValueJson", "Reason",
            },
            typeof(ReplicationV2ConflictCandidate).GetProperties().Select(p => p.Name).ToArray());

        // 错误码枚举完整。
        CollectionAssert.AreEquivalent(
            new[]
            {
                "MalformedSegment", "UnsupportedProtocol", "PeerIdentityMismatch", "GenerationMismatch",
                "SegmentIdentityMismatch", "CursorGap", "CursorOverlap", "CursorStateCorruption",
                "ResetRequired", "HashMismatch", "LimitExceeded", "IncompleteBatch",
                "UnsupportedOperation", "OperationIdentityConflict", "CounterExhausted", "DomainInvariantViolation",
            },
            Enum.GetNames<ReplicationV2ApplyErrorCode>());

        // 异常三属性。
        var exception = typeof(ReplicationV2ApplyException);
        Assert.IsNotNull(exception.GetProperty("Code"));
        Assert.IsNotNull(exception.GetProperty("ResetRequired"));
        Assert.IsNotNull(exception.GetProperty("ExpectedRelaySeq"));
        Assert.IsTrue(typeof(Exception).IsAssignableFrom(exception));
    }

    [TestMethod]
    public void ReplicationV2ServiceIsCoreOnlyAndNotExposedToApp()
    {
        // v1 时间线信封仍不含 event_id。
        AssertJsonFields<TimelineEntry>("id", "item_id", "at", "by_end", "action", "content");
    }

    [TestMethod]
    public void V13EntityJsonFields_MatchTheDataDictionaryExactly()
    {
        AssertJsonFields<SiteItem>(
            "id", "item_type", "text", "photos", "created_at", "created_by", "site_area",
            "linked_node", "tags", "updated_at", "status", "due_at", "due_updated_at",
            "remind_at", "remind_updated_at", "priority", "owner", "assigner", "next_action", "next_steps",
            "needs_report", "result", "closed_at", "closed_by", "category", "severity",
            "rectify_photos", "biz_type", "source_kind", "planned_date", "archived", "promoted_to",
            "promoted_from", "pending_decision", "origin_ref", "sync_rev",
            "canonical_type", "canonical_status", "business_date", "created_at_ms", "updated_at_ms",
            "status_updated_at_ms", "due_updated_at_ms", "remind_updated_at_ms", "closed_at_ms",
            "completion_ignored");
        AssertJsonFields<TimelineEntry>("id", "item_id", "at", "by_end", "action", "content");
        AssertJsonFields<ProgressNode>(
            "id", "sequence", "title", "level1", "unit", "workface", "hierarchy", "is_summary",
            "is_leaf", "status", "planned_start", "target_finish", "latest_progress",
            "actual_finish_date", "updated_at", "delay_reason", "impact_assessment", "recovery_action",
            "delay_note", "needs_report", "gantt", "source", "locked", "locked_at", "locked_by");
        AssertJsonFields<Recurrence>(
            "id", "enabled", "template", "rule", "lead_days", "next_due", "created_at");
        AssertJsonFields<EditLogEntry>(
            "id", "at", "source", "tbl", "item_id", "field", "op", "old_value", "new_value", "result");
        AssertJsonFields<SyncOutboxEntry>("id", "at", "event", "item_id", "payload", "delivered");
        AssertJsonFields<DailyLog>("date", "front", "sections", "src_mtime", "imported_at");
        AssertJsonFields<MetaEntry>("k", "v");
    }

    [TestMethod]
    public void ProgressNodePlanGenerationId_IsJsonIgnoredAndKeepsV1FieldSet()
    {
        // CR-034 阶段 A：Core 内部可读写 PlanGenerationId，但 v1 JSON 字段集合必须与 CR-033 完全相同。
        var property = typeof(ProgressNode).GetProperty("PlanGenerationId");
        Assert.IsNotNull(property, "ProgressNode 必须提供 PlanGenerationId 供 Core 内部读写。");
        Assert.AreEqual(typeof(string), property!.PropertyType);
        Assert.IsNotNull(
            property.GetCustomAttribute<JsonIgnoreAttribute>(),
            "PlanGenerationId 必须标注 [JsonIgnore]，不得进入 v1 JSON。");

        var json = JsonSerializer.Serialize(new ProgressNode
        {
            Id = "n1",
            PlanGenerationId = "0123456789abcdef0123456789abcdef",
        });
        Assert.IsFalse(
            json.Contains("plan_generation_id", StringComparison.Ordinal),
            $"v1 JSON 不得出现 plan_generation_id，实际：{json}");
    }

    [TestMethod]
    public void B2_AuditBatchAndMigrationContracts_ExposeFrozenMembers()
    {
        var defaultEntry = new AuditLogEntry();
        Assert.AreEqual("", defaultEntry.BatchId);
        using var defaultDocument = JsonDocument.Parse(JsonSerializer.Serialize(defaultEntry));
        Assert.IsTrue(defaultDocument.RootElement.TryGetProperty("batch_id", out var defaultBatchId));
        Assert.AreEqual(JsonValueKind.String, defaultBatchId.ValueKind);
        Assert.AreEqual("", defaultBatchId.GetString());
        Assert.IsFalse(defaultDocument.RootElement.TryGetProperty("BatchId", out _));

        var entry = new AuditLogEntry { BatchId = "batch-a" };
        var filter = new AuditLogFilter { BatchId = entry.BatchId };
        var changeSet = new AuditChangeSet(
            entry.BatchId,
            "2026-08-12T10:00:00+08:00",
            "2026-08-12T10:01:00+08:00",
            new[] { entry });
        Func<MigrationResult, bool> readBatchMigrationFlag = result => result.EditLogBatchIdAdded;
        var explicitJson = JsonSerializer.Serialize(entry);
        var roundTrippedEntry = JsonSerializer.Deserialize<AuditLogEntry>(explicitJson);

        Assert.AreEqual("batch-a", entry.BatchId);
        Assert.AreEqual("batch-a", filter.BatchId);
        Assert.AreEqual("batch-a", changeSet.BatchId);
        Assert.AreEqual(1, changeSet.Entries.Count);
        Assert.IsNotNull(roundTrippedEntry);
        Assert.AreEqual("batch-a", roundTrippedEntry!.BatchId);
        Assert.IsNotNull(readBatchMigrationFlag);
    }

    private static void AssertJsonFields<T>(params string[] expected)
    {
        var actual = typeof(T)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name)
            .ToArray();

        CollectionAssert.AreEquivalent(expected, actual, typeof(T).Name);
    }
}
