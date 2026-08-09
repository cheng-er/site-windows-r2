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

    Task<SiteItem> CloseAsync(
        string itemId,
        string result,
        CloseMode mode,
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
    Task<IReadOnlyList<ReminderCandidate>> ScanAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkFiredAsync(
        string itemId,
        ReminderKind kind,
        string at,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Frozen in W3-B: maintenance operations that own local SQLite snapshots and their retention.
/// </summary>
public interface IMaintenanceService
{
    Task<BackupResult> BackupAsync(CancellationToken cancellationToken = default);

    Task<BackupStatus> LastBackupAsync(CancellationToken cancellationToken = default);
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

/// <summary>冻结于 W3-B：v1.1 至 v1.4 的显式、幂等升级能力。</summary>
public interface ISchemaMigrator
{
    Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default);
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

    ISchemaMigrator CreateMigrator(string databasePath);

    ISyncService CreateSyncService(
        string databasePath,
        IRemoteStore remoteStore,
        SyncOptions options);

    ISyncService CreateSyncServiceFromConfig(string databasePath, string configPath);

    ISyncScheduler CreateSyncScheduler(ISyncService syncService, TimeSpan? interval = null);
}
