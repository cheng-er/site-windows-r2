using System.Text.Json.Serialization;

namespace SiteWindows.Core.Models;

public sealed record SiteItem
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    /// <summary>Legacy-safe projection retained for pre-1.1 consumers.</summary>
    [JsonPropertyName("item_type")] public string ItemType { get; init; } = "";
    /// <summary>Authoritative five-way shared record type.</summary>
    [JsonPropertyName("canonical_type")] public string CanonicalType { get; init; } = "";
    [JsonPropertyName("text")] public string Text { get; init; } = "";
    [JsonPropertyName("photos")] public string Photos { get; init; } = "[]";
    [JsonPropertyName("created_at")] public string CreatedAt { get; init; } = "";
    [JsonPropertyName("created_by")] public string CreatedBy { get; init; } = "";
    [JsonPropertyName("site_area")] public string SiteArea { get; init; } = "";
    [JsonPropertyName("linked_node")] public string LinkedNode { get; init; } = "";
    [JsonPropertyName("tags")] public string Tags { get; init; } = "[]";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; init; } = "";
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    /// <summary>Authoritative six-state shared lifecycle value.</summary>
    [JsonPropertyName("canonical_status")] public string CanonicalStatus { get; init; } = "";
    [JsonPropertyName("due_at")] public string DueAt { get; init; } = "";
    [JsonPropertyName("due_updated_at")] public string DueUpdatedAt { get; init; } = "";
    [JsonPropertyName("remind_at")] public string RemindAt { get; init; } = "";
    [JsonPropertyName("remind_updated_at")] public string RemindUpdatedAt { get; init; } = "";
    [JsonPropertyName("priority")] public string Priority { get; init; } = "";
    [JsonPropertyName("owner")] public string Owner { get; init; } = "";
    [JsonPropertyName("assigner")] public string Assigner { get; init; } = "";
    [JsonPropertyName("next_action")] public string NextAction { get; init; } = "";
    [JsonPropertyName("next_steps")] public string NextSteps { get; init; } = "[]";
    [JsonPropertyName("needs_report")] public int NeedsReport { get; init; }
    [JsonPropertyName("result")] public string Result { get; init; } = "";
    [JsonPropertyName("closed_at")] public string ClosedAt { get; init; } = "";
    [JsonPropertyName("closed_by")] public string ClosedBy { get; init; } = "";
    [JsonPropertyName("category")] public string Category { get; init; } = "";
    [JsonPropertyName("severity")] public string Severity { get; init; } = "";
    [JsonPropertyName("rectify_photos")] public string RectifyPhotos { get; init; } = "[]";
    [JsonPropertyName("biz_type")] public string BizType { get; init; } = "";
    [JsonPropertyName("source_kind")] public string SourceKind { get; init; } = "";
    [JsonPropertyName("planned_date")] public string PlannedDate { get; init; } = "";
    [JsonPropertyName("archived")] public int Archived { get; init; }
    [JsonPropertyName("promoted_to")] public string PromotedTo { get; init; } = "";
    [JsonPropertyName("promoted_from")] public string PromotedFrom { get; init; } = "";
    [JsonPropertyName("pending_decision")] public int PendingDecision { get; init; }
    [JsonPropertyName("origin_ref")] public string OriginRef { get; init; } = "";
    [JsonPropertyName("sync_rev")] public int SyncRev { get; init; }
    [JsonPropertyName("business_date")] public string BusinessDate { get; init; } = "";
    [JsonPropertyName("created_at_ms")] public long CreatedAtMillis { get; init; }
    [JsonPropertyName("updated_at_ms")] public long UpdatedAtMillis { get; init; }
    /// <summary>Independent lifecycle LWW version; content/management edits must not supersede it.</summary>
    [JsonPropertyName("status_updated_at_ms")] public long StatusUpdatedAtMillis { get; init; }
    [JsonPropertyName("due_updated_at_ms")] public long DueUpdatedAtMillis { get; init; }
    [JsonPropertyName("remind_updated_at_ms")] public long RemindUpdatedAtMillis { get; init; }
    [JsonPropertyName("closed_at_ms")] public long ClosedAtMillis { get; init; }

    /// <summary>
    /// CR-100：1 = 用户在待补全队列里按过「不补全」，此后这条永不再进队列。
    /// 电脑端本地状态，不参与同步（不在 <c>ItemSurface.ReplicatedFields</c> 里）。
    /// </summary>
    [JsonPropertyName("completion_ignored")] public int CompletionIgnored { get; init; }
}

public sealed record TimelineEntry
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("item_id")] public string ItemId { get; init; } = "";
    [JsonPropertyName("at")] public string At { get; init; } = "";
    [JsonPropertyName("by_end")] public string ByEnd { get; init; } = "";
    [JsonPropertyName("action")] public string Action { get; init; } = "";
    [JsonPropertyName("content")] public string Content { get; init; } = "";
    /// <summary>CR-031：稳定事件标识（append op_id 或 legacy:{device_id}:{id}）。不进入 v1 序列化。</summary>
    [JsonIgnore] public string EventId { get; init; } = "";
}

public sealed record ProgressNode
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("sequence")] public string Sequence { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("level1")] public string Level1 { get; init; } = "";
    [JsonPropertyName("unit")] public string Unit { get; init; } = "";
    [JsonPropertyName("workface")] public string Workface { get; init; } = "";
    [JsonPropertyName("hierarchy")] public string Hierarchy { get; init; } = "";
    [JsonPropertyName("is_summary")] public int IsSummary { get; init; }
    [JsonPropertyName("is_leaf")] public int IsLeaf { get; init; }
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    [JsonPropertyName("planned_start")] public string PlannedStart { get; init; } = "";
    [JsonPropertyName("target_finish")] public string TargetFinish { get; init; } = "";
    [JsonPropertyName("latest_progress")] public string LatestProgress { get; init; } = "";
    [JsonPropertyName("actual_finish_date")] public string ActualFinishDate { get; init; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; init; } = "";
    [JsonPropertyName("delay_reason")] public string DelayReason { get; init; } = "";
    [JsonPropertyName("impact_assessment")] public string ImpactAssessment { get; init; } = "";
    [JsonPropertyName("recovery_action")] public string RecoveryAction { get; init; } = "";
    [JsonPropertyName("delay_note")] public string DelayNote { get; init; } = "";
    [JsonPropertyName("needs_report")] public int NeedsReport { get; init; }
    [JsonPropertyName("gantt")] public string Gantt { get; init; } = "{}";
    [JsonPropertyName("source")] public string Source { get; init; } = "{}";
    [JsonPropertyName("locked")] public int Locked { get; init; }
    [JsonPropertyName("locked_at")] public string LockedAt { get; init; } = "";
    [JsonPropertyName("locked_by")] public string LockedBy { get; init; } = "";
    /// <summary>CR-034：计划代际 ID（内部读写，不进入 v1 JSON）。</summary>
    [JsonIgnore] public string PlanGenerationId { get; init; } = "";
}

public sealed record Recurrence
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("enabled")] public int Enabled { get; init; }
    [JsonPropertyName("template")] public string Template { get; init; } = "";
    [JsonPropertyName("rule")] public string Rule { get; init; } = "";
    [JsonPropertyName("lead_days")] public int LeadDays { get; init; }
    [JsonPropertyName("next_due")] public string NextDue { get; init; } = "";
    [JsonPropertyName("created_at")] public string CreatedAt { get; init; } = "";
}

public sealed record EditLogEntry
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("at")] public string At { get; init; } = "";
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("tbl")] public string Table { get; init; } = "";
    [JsonPropertyName("item_id")] public string ItemId { get; init; } = "";
    [JsonPropertyName("field")] public string Field { get; init; } = "";
    [JsonPropertyName("op")] public string Operation { get; init; } = "";
    [JsonPropertyName("old_value")] public string OldValue { get; init; } = "";
    [JsonPropertyName("new_value")] public string NewValue { get; init; } = "";
    [JsonPropertyName("result")] public string Result { get; init; } = "";
}

/// <summary>R1-补遗新增：edit_log 只读审计视图。</summary>
public sealed record AuditLogEntry
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("at")] public string At { get; init; } = "";
    [JsonPropertyName("batch_id")] public string BatchId { get; init; } = "";
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("tbl")] public string Table { get; init; } = "";
    [JsonPropertyName("item_id")] public string ItemId { get; init; } = "";
    [JsonPropertyName("field")] public string Field { get; init; } = "";
    [JsonPropertyName("op")] public string Operation { get; init; } = "";
    [JsonPropertyName("old_value")] public string OldValue { get; init; } = "";
    [JsonPropertyName("new_value")] public string NewValue { get; init; } = "";
    [JsonPropertyName("result")] public string Result { get; init; } = "";
}

/// <summary>R1-补遗新增：edit_log 查询过滤条件。</summary>
public sealed record AuditLogFilter
{
    public string? FromDate { get; init; }
    public string? ToDate { get; init; }
    public string? ItemId { get; init; }
    public string? Source { get; init; }
    public string? BatchId { get; init; }
    public int? Limit { get; init; }
}

public sealed record AuditChangeSet(
    string BatchId,
    string FirstAt,
    string LastAt,
    IReadOnlyList<AuditLogEntry> Entries);

public sealed record SyncOutboxEntry
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("at")] public string At { get; init; } = "";
    [JsonPropertyName("event")] public string Event { get; init; } = "";
    [JsonPropertyName("item_id")] public string ItemId { get; init; } = "";
    [JsonPropertyName("payload")] public string Payload { get; init; } = "{}";
    [JsonPropertyName("delivered")] public int Delivered { get; init; }
}

public sealed record DailyLog
{
    [JsonPropertyName("date")] public string Date { get; init; } = "";
    [JsonPropertyName("front")] public string Front { get; init; } = "";
    [JsonPropertyName("sections")] public string Sections { get; init; } = "";
    [JsonPropertyName("src_mtime")] public double SourceModifiedTime { get; init; }
    [JsonPropertyName("imported_at")] public string ImportedAt { get; init; } = "";
}

/// <summary>M2-多端P1：端点文件顶层结构（只读导出/解析）。</summary>
public sealed record PeerEndpointState
{
    [JsonPropertyName("schema_version")] public string SchemaVersion { get; init; } = "1.0";
    [JsonPropertyName("device_id")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("generated_at")] public string GeneratedAt { get; init; } = "";
    [JsonPropertyName("sync_rev_watermark")] public int SyncRevWatermark { get; init; }
    [JsonPropertyName("items")] public IReadOnlyList<SiteItem> Items { get; init; } = Array.Empty<SiteItem>();
    [JsonPropertyName("timeline")] public IReadOnlyList<TimelineEntry> Timeline { get; init; } = Array.Empty<TimelineEntry>();
    [JsonPropertyName("next_steps")] public IReadOnlyList<NextStepsSnapshot> NextSteps { get; init; } = Array.Empty<NextStepsSnapshot>();
    [JsonPropertyName("recurrences")] public IReadOnlyList<Recurrence> Recurrences { get; init; } = Array.Empty<Recurrence>();
    [JsonPropertyName("progress_nodes")] public IReadOnlyList<ProgressNode> ProgressNodes { get; init; } = Array.Empty<ProgressNode>();
    [JsonPropertyName("daily_logs")] public IReadOnlyList<DailyLog> DailyLogs { get; init; } = Array.Empty<DailyLog>();
    [JsonPropertyName("tombstones")] public IReadOnlyList<TombstoneEntry> Tombstones { get; init; } = Array.Empty<TombstoneEntry>();
}

public sealed record NextStepsSnapshot
{
    [JsonPropertyName("item_id")] public string ItemId { get; init; } = "";
    [JsonPropertyName("next_steps")] public string NextSteps { get; init; } = "[]";
}

public sealed record TombstoneEntry
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("tbl")] public string Table { get; init; } = "";
    [JsonPropertyName("deleted_at")] public string DeletedAt { get; init; } = "";
    [JsonPropertyName("by_device")] public string ByDevice { get; init; } = "";
}

/// <summary>M2-多端P1：ParsePeerStateAsync 返回的只读摘要。</summary>
public sealed record PeerStateSummary
{
    public string DeviceId { get; init; } = "";
    public string GeneratedAt { get; init; } = "";
    public int ItemCount { get; init; }
    public int TimelineCount { get; init; }
    public int NextStepsCount { get; init; }
    public int RecurrenceCount { get; init; }
    public int ProgressNodeCount { get; init; }
    public int DailyLogCount { get; init; }
    public int TombstoneCount { get; init; }
}

/// <summary>M2-多端P1：本机多端身份配置（deviceId 由 Core 管理，其余由 App 注册表管理）。</summary>
public sealed record PeerDeviceConfig
{
    public string DeviceId { get; init; } = "";
    public string Role { get; init; } = "";
    public string Remark { get; init; } = "";
    public bool Enabled { get; init; }
}

/// <summary>M2-多端P1：端点文件交换结果。</summary>
public sealed record PeerExchangeResult
{
    public string UploadedPath { get; init; } = "";
    public IReadOnlyList<PeerStateSummary> PeerSummaries { get; init; } = Array.Empty<PeerStateSummary>();
    public string Error { get; init; } = "";
    public bool Succeeded => string.IsNullOrWhiteSpace(Error);
}

/// <summary>M4-多端P2：单个对端快照的合并统计。</summary>
public sealed record PeerMergeResult
{
    public string PeerId { get; init; } = "";
    public DateTimeOffset MergedAt { get; init; }
    public int PreviousCursor { get; init; }
    public int Cursor { get; init; }
    public bool Skipped { get; init; }
    public int AddedCount { get; init; }
    public int UpdatedCount { get; init; }
    public int DeletedCount { get; init; }
    public int TimelineAddedCount { get; init; }
    public int ConflictCount { get; init; }
    public int RelayedEventCount { get; init; }
    public int AppliedCount => AddedCount + UpdatedCount + DeletedCount + TimelineAddedCount;
}

public sealed record PeerC2CPeerResult
{
    public string DeviceId { get; init; } = "";
    public string GeneratedAt { get; init; } = "";
    public PeerMergeResult Merge { get; init; } = new();
    public string Error { get; init; } = "";
    public bool Succeeded => string.IsNullOrWhiteSpace(Error);
}

public sealed record PeerC2CRunResult
{
    public string UploadedPath { get; init; } = "";
    public int PublishedRevision { get; init; }
    public IReadOnlyList<PeerC2CPeerResult> Peers { get; init; } = Array.Empty<PeerC2CPeerResult>();
    public string Error { get; init; } = "";
    public bool Succeeded => string.IsNullOrWhiteSpace(Error) && Peers.All(peer => peer.Succeeded);
    public int AppliedCount => Peers.Where(peer => peer.Succeeded).Sum(peer => peer.Merge.AppliedCount);
    public int ConflictCount => Peers.Where(peer => peer.Succeeded).Sum(peer => peer.Merge.ConflictCount);
}

/// <summary>M3-CR010：工程进度节点编辑补丁。</summary>
public sealed record ProgressNodePatch
{
    public string? PlannedStart { get; init; }
    public string? TargetFinish { get; init; }
    public string? Status { get; init; }
    public string? LatestProgress { get; init; }
    public string? ActualFinishDate { get; init; }
    public string? DelayReason { get; init; }
    public string? ImpactAssessment { get; init; }
    public string? RecoveryAction { get; init; }
    public string? DelayNote { get; init; }
    public int? NeedsReport { get; init; }
}

/// <summary>M3-CR010：新建本地进度节点草稿。</summary>
public sealed record ProgressNodeDraft
{
    public string Id { get; init; } = "";
    public string Sequence { get; init; } = "";
    public string Title { get; init; } = "";
    public string Level1 { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Workface { get; init; } = "";
    public string Hierarchy { get; init; } = "";
    public int IsSummary { get; init; }
    public int IsLeaf { get; init; }
    public string Status { get; init; } = "";
    public string PlannedStart { get; init; } = "";
    public string TargetFinish { get; init; } = "";
    public string LatestProgress { get; init; } = "";
    public string ActualFinishDate { get; init; } = "";
    public string DelayReason { get; init; } = "";
    public string ImpactAssessment { get; init; } = "";
    public string RecoveryAction { get; init; } = "";
    public string DelayNote { get; init; } = "";
    public int NeedsReport { get; init; }
    public string Gantt { get; init; } = "{}";
    public string Source { get; init; } = "{}";
}

/// <summary>M3-CR010：年度计划导入结果。</summary>
public sealed record ProgressImportResult
{
    public int Cleared { get; init; }
    public int Loaded { get; init; }
}

public sealed record ProgressImportLinkImpact(
    string NodeId,
    string Sequence,
    string Title,
    IReadOnlyList<string> ReferencingItemIds);

public sealed record ProgressImportImpact(
    int ExistingNodeCount,
    int IncomingNodeCount,
    IReadOnlyList<ProgressImportLinkImpact> RemovedReferencedNodes);

public sealed record MetaEntry
{
    [JsonPropertyName("k")] public string Key { get; init; } = "";
    [JsonPropertyName("v")] public string Value { get; init; } = "";
}

public sealed record CalendarItemGroup(IReadOnlyList<SiteItem> Items)
{
    public int Count => Items.Count;
}

public sealed record CalendarDay(
    DateOnly Day,
    CalendarItemGroup Created,
    CalendarItemGroup Closed,
    CalendarItemGroup Due,
    CalendarItemGroup Remind);

public sealed record MigrationResult(
    string SchemaVersion,
    int AppliedChangeCount,
    bool RemindAtAdded,
    bool RemindUpdatedAtAdded,
    bool RecurrencesTableCreated,
    bool SchemaVersionUpdated,
    bool NextStepsAdded,
    bool ReminderFiredTableCreated,
    bool TombstonesTableCreated,
    bool ProgressNodesLockedAdded,
    bool TombstonesPrimaryKeyRebuilt,
    bool ReplicationOpsTableCreated,
    bool ReplicationFieldVersionsTableCreated,
    bool ReplicationPeerCursorsTableCreated,
    bool TimelineEventIdAdded,
    bool SyncConflictsTableCreated,
    bool ProgressNodesPlanGenerationAdded,
    bool EditLogBatchIdAdded = false,
    bool CanonicalModelColumnsAdded = false,
    bool MobileTombstonesTableCreated = false,
    bool StatusUpdatedAtMillisAdded = false,
    bool MobileCounterpartsTableCreated = false,
    /// <summary>CR-100 schema 2.4：待补全「不补全」标记列（电脑端本地，不进复制面）。</summary>
    bool CompletionIgnoredAdded = false);

/// <summary>Reminder kinds stored in the computer-local fired ledger.</summary>
public enum ReminderKind
{
    Due,
    Remind,
}

/// <summary>A pending local notification with its display label and item summary.</summary>
public sealed record ReminderCandidate(
    string ItemId,
    ReminderKind Kind,
    string At,
    string KindLabel,
    string Summary);

/// <summary>Outcome of an SQLite snapshot backup and retention pass.</summary>
public sealed record BackupResult(
    string Path,
    DateTimeOffset BackupAt,
    int BackupCount,
    int PrunedCount);

/// <summary>Current local snapshot state for the settings screen.</summary>
public sealed record BackupStatus(
    DateTimeOffset? LastBackupAt,
    int ExistingCount);

/// <summary>Outcome of a startup backup-audit reconciliation pass (CR-024B, D9).</summary>
public sealed record BackupReconciliationResult(
    int Backfilled,
    int Cleaned);
