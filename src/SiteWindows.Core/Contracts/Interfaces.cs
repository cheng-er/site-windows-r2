using SiteWindows.Core.Models;

namespace SiteWindows.Core.Contracts;

/// <summary>冻结于 B1：事项只读查询契约。</summary>
public interface IItemStore
{
    Task<IReadOnlyList<SiteItem>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SiteItem>> GetByTypeAsync(
        string itemType,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SiteItem>> GetByStatusAsync(
        string status,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：卷宗时间线只读查询契约。</summary>
public interface ITimelineStore
{
    Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(
        string itemId,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：工程进度节点只读查询契约。</summary>
public interface IProgressNodeStore
{
    Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：日历四组聚合只读查询契约。</summary>
public interface ICalendarQueryService
{
    Task<CalendarDay> GetCalendarDayAsync(
        DateOnly day,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：按日期读取一行日报索引的只读契约。</summary>
public interface IDailyLogStore
{
    Task<DailyLog?> GetByDateAsync(
        DateOnly day,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：前端唯一的只读数据能力入口。</summary>
public interface IQueryService : IItemStore, ITimelineStore, IProgressNodeStore, ICalendarQueryService, IDailyLogStore
{
}

/// <summary>
/// 冻结于 B2-R：唯一写入入口。所有变更经由实现统一维护审计、修订号、时间线与下行事件。
/// </summary>
public interface IItemWriter
{
    Task<SiteItem> CreateAsync(
        ItemDraft draft,
        CancellationToken cancellationToken = default);

    Task<SiteItem> PatchAsync(
        string itemId,
        ItemPatch patch,
        CancellationToken cancellationToken = default);

    Task<SiteItem> SetStepDoneAsync(
        string itemId,
        int stepIndex,
        bool done,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes only a non-terminal shared lifecycle state.  Terminal transitions deliberately
    /// stay on <see cref="CloseAsync"/> so result and checklist rules cannot be bypassed by an
    /// ordinary patch.
    /// </summary>
    Task<SiteItem> SetLifecycleStatusAsync(
        string itemId,
        string canonicalStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// CR-100：把一条事项永久移出「待补全」队列（或撤销）。这是电脑端本地的 UI 状态，
    /// 不参与同步，也不改变事项本身的可闭环性——它只是说"这条不用补了"。
    /// </summary>
    Task<SiteItem> SetCompletionIgnoredAsync(
        string itemId,
        bool ignored,
        CancellationToken cancellationToken = default);

    Task<SiteItem> CloseAsync(
        string itemId,
        string result,
        CloseMode mode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a shared record by soft-archiving its item row and emitting a mobile tombstone.
    /// This is deliberately distinct from promotion archival, which preserves a live relation.
    /// </summary>
    Task<SiteItem> DeleteAsync(
        string itemId,
        CancellationToken cancellationToken = default);

    Task<TimelineEntry> AppendTimelineAsync(
        string itemId,
        TimelineAppendRequest request,
        CancellationToken cancellationToken = default);

    Task<PromotionResult> PromoteAsync(
        string noteId,
        PromotionDraft draft,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Frozen in W3-B: computer-local reminder scanning and fired-ledger capability. The fired
/// ledger is deliberately outside the sync protocol so each endpoint owns its own notifications.
/// </summary>
public interface IReminderService
{
    Task<ReminderScanResult> ScanAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkFiredAsync(
        string itemId,
        ReminderKind kind,
        string at,
        CancellationToken cancellationToken = default);
}

/// <summary>B1/R3：设置页诊断四项的 Core 只读服务；不产生任何写。</summary>
public interface ISettingsDiagnosticsService
{
    Task<SettingsDiagnosticsSnapshot> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Frozen in W3-B: maintenance operations that own local SQLite snapshots and their retention.
/// </summary>
public interface IMaintenanceService
{
    Task<BackupResult> BackupAsync(CancellationToken cancellationToken = default);

    Task<BackupStatus> LastBackupAsync(CancellationToken cancellationToken = default);

    Task<BackupReconciliationResult> ReconcileBackupsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Frozen in W4-B: computer-local recurrence CRUD and idempotent settlement capability.
/// Recurrence definitions never enter the sync protocol; generated tasks use IItemWriter.
/// </summary>
public interface IRecurrenceService
{
    Task<IReadOnlyList<Recurrence>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<Recurrence?> GetByIdAsync(
        string recurrenceId,
        CancellationToken cancellationToken = default);

    Task<Recurrence> CreateAsync(
        RecurrenceDraft draft,
        CancellationToken cancellationToken = default);

    Task<Recurrence> UpdateAsync(
        string recurrenceId,
        RecurrenceUpdate update,
        CancellationToken cancellationToken = default);

    Task<Recurrence> SetEnabledAsync(
        string recurrenceId,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(
        string recurrenceId,
        CancellationToken cancellationToken = default);

    Task<RecurrenceSettlementResult> SettleAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Frozen in W4-B: OpenAI-compatible suggestions. Every method is advisory and must never write
/// application data. When configuration is disabled or incomplete, rule fallback stays local.
/// </summary>
public interface IAiClient : IDisposable
{
    bool IsConfigured { get; }

    Task<bool> TestAsync(CancellationToken cancellationToken = default);

    Task<AiPrefillSuggestion> PrefillAsync(
        string text,
        CancellationToken cancellationToken = default);

    Task<AiSniffSuggestion> SniffAsync(
        string text,
        CancellationToken cancellationToken = default);

    Task<AiReviewSuggestion> ReviewAsync(
        string statisticsSummary,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AiRecurrenceSuggestion>> SuggestRecurrenceAsync(
        IReadOnlyList<RecentTaskSummary> recentTasks,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ObligationSuggestion>> ScanObligationsAsync(
        IReadOnlyList<DailyTextInput> texts,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport abstraction used by synchronization. Implementations must never disclose credentials
/// in exceptions, return values, or logs.
/// </summary>
public interface IRemoteStore
{
    bool IsWritable { get; }

    Task<RemoteFile?> GetAsync(
        string path,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken = default);

    Task PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken = default);
}

/// <summary>One idempotent inbound pass from the site-record source.</summary>
public interface IIngestService
{
    Task<IngestResult> IngestAsync(CancellationToken cancellationToken = default);
}

/// <summary>One outbound pass for the protocol downlink and the mobile snapshot.</summary>
public interface IExportService
{
    Task<ExportResult> ExportAsync(CancellationToken cancellationToken = default);
}

/// <summary>Full B2 synchronization capability exposed to the application layer.</summary>
public interface ISyncService : IIngestService, IExportService
{
    Task<SyncOnceResult> SyncOnceAsync(CancellationToken cancellationToken = default);
}

/// <summary>Controllable periodic synchronization loop for the application layer.</summary>
public interface ISyncScheduler : IAsyncDisposable
{
    bool IsRunning { get; }

    string? LastFailure { get; }

    DateTimeOffset? LastFailureAt { get; }

    void Start();

    Task StopAsync();
}

/// <summary>冻结于 W3-B：v1.1 至 v1.5 的显式、幂等升级能力。</summary>
public interface ISchemaMigrator
{
    Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default);
}

/// <summary>R1-补遗新增：edit_log 只读审计查询与导出。只读，不经写门。</summary>
public interface IAuditLogStore
{
    Task<IReadOnlyList<AuditLogEntry>> QueryAsync(
        AuditLogFilter filter, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditChangeSet>> QueryChangeSetsAsync(
        AuditLogFilter filter, CancellationToken cancellationToken = default);

    Task<string> ExportJsonlAsync(
        AuditLogFilter filter, CancellationToken cancellationToken = default);
}

/// <summary>M2-多端P1：新增独立接口。只导出本机状态/解析对端状态，P1 不合并、不写 items。</summary>
public interface IPeerReplicationService
{
    /// <summary>导出本机内容表状态为端点文件 JSON。generatedAt 由上层传入以便测试。</summary>
    Task<string> ExportEndpointStateAsync(string generatedAt, CancellationToken ct = default);

    /// <summary>解析对端端点文件内容为只读摘要。P1 不写 console.db。</summary>
    Task<PeerStateSummary> ParsePeerStateAsync(string peerJson, CancellationToken ct = default);
}

/// <summary>M2-多端P1：deviceId 读写。首次读取不存在时生成稳定随机串并写 meta。</summary>
public interface IPeerDeviceService
{
    Task<string> GetOrCreateDeviceIdAsync(CancellationToken ct = default);
}

/// <summary>M2-多端P1：端点文件传输。封装 WebDAV PUT/GET，App 不直连远端。</summary>
public interface IPeerEndpointTransport
{
    Task<PeerExchangeResult> ExchangeAsync(
        IPeerReplicationService peerService,
        string deviceId,
        CancellationToken ct = default);
}

/// <summary>M4-多端P2：将一个完整对端快照事务化合并进本机副本库。</summary>
public interface IPeerMergeService
{
    Task<PeerMergeResult> MergePeerStateAsync(
        string peerJson,
        DateTimeOffset now,
        CancellationToken ct = default);
}

/// <summary>M4-多端P2：一次端点发布、拉取、逐对端合并及再次发布。</summary>
public interface IPeerC2CService
{
    Task<PeerC2CRunResult> SyncOnceAsync(
        string deviceId,
        bool relayPhoneChanges,
        DateTimeOffset now,
        CancellationToken ct = default);
}

/// <summary>M3-CR010：工程进度节点写路径；每次增删改均写入审计历史。</summary>
public interface IProgressNodeWriter
{
    Task<ProgressNode> UpdateNodeAsync(
        string id,
        ProgressNodePatch patch,
        CancellationToken ct = default);

    Task<ProgressNode> AddLocalNodeAsync(
        ProgressNodeDraft draft,
        CancellationToken ct = default);

    Task DeleteNodeAsync(
        string id,
        CancellationToken ct = default);

    /// <summary>兼容冻结签名；CR-010-R 已移除锁能力，调用将返回不支持。</summary>
    Task<ProgressNode> SetLockedAsync(
        string id,
        bool locked,
        CancellationToken ct = default);
}

/// <summary>M3-CR010：MPP 年度计划导入（C# 替代 Python sync.py:582）。</summary>
public interface IProgressImportService
{
    Task<ProgressImportResult> ImportYearlyPlanAsync(
        string jsonPath,
        CancellationToken ct = default);

    /// <summary>L-2：导入时重校验 —— 文件与库状态可能已在预览之后变化；
    /// 与用户确认过的影响不一致时大声中止，绝不把用户没确认的破坏量做进去。</summary>
    Task<ProgressImportResult> ImportYearlyPlanAsync(
        string jsonPath,
        ProgressImportImpact confirmedImpact,
        CancellationToken ct = default);

    Task<ProgressImportImpact> PreviewYearlyPlanImpactAsync(
        string jsonPath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 冻结于 B2：Core 组合根；应用层只保存接口实例。后续新增或变更能力须经设计方裁决。
/// </summary>
public interface ISiteWindowsCoreFactory
{
    IQueryService OpenReadOnly(string databasePath);

    IItemWriter OpenWriter(string databasePath);

    IReminderService OpenReminderService(string databasePath);

    IMaintenanceService OpenMaintenanceService(string databasePath);

    ISettingsDiagnosticsService OpenSettingsDiagnosticsService(string databasePath);

    IRecurrenceService OpenRecurrenceService(string databasePath);

    IAiClient CreateAiClientFromConfig(
        string configPath,
        IReadOnlyList<AiSiteDictionaryEntry>? siteDictionary = null,
        HttpMessageHandler? httpMessageHandler = null);

    ISchemaMigrator CreateMigrator(string databasePath);

    ISyncService CreateSyncService(
        string databasePath,
        IRemoteStore remoteStore,
        SyncOptions options);

    ISyncService CreateSyncServiceFromConfig(string databasePath, string configPath);

    ISyncScheduler CreateSyncScheduler(ISyncService syncService, TimeSpan? interval = null);

    IAuditLogStore OpenAuditLogStore(string databasePath);

    IPeerReplicationService OpenPeerReplicationService(string databasePath);

    IPeerDeviceService OpenPeerDeviceService(string databasePath);

    IPeerEndpointTransport OpenPeerEndpointTransport(string configPath);

    IPeerMergeService OpenPeerMergeService(string databasePath, bool relayPhoneChanges = false);

    IPeerC2CService OpenPeerC2CService(string databasePath, string configPath);

    IReplicationV2MergeService OpenReplicationV2MergeService(string databasePath);

    ISyncConflictService OpenSyncConflictService(string databasePath);

    IProgressNodeWriter OpenProgressNodeWriter(string databasePath);

    IProgressImportService OpenProgressImportService(string databasePath);
}

/// <summary>CR-033：冲突箱查询与 Writer 型恢复。实现只在 Core 中打开 SQLite。</summary>
public interface ISyncConflictService
{
    /// <summary>只查 status='open'，顺序固定 detected_at DESC, conflict_id。</summary>
    Task<IReadOnlyList<SyncConflictRecord>> ListOpenAsync(
        CancellationToken cancellationToken = default);

    /// <summary>四种解决动作；reapply_loser/custom 必须是 Core Writer 事务。</summary>
    Task<SyncConflictResolutionResult> ResolveAsync(
        SyncConflictResolutionRequest request,
        CancellationToken cancellationToken = default);
}
