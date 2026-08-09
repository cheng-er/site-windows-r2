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
/// 冻结于 B1：唯一写入入口。所有变更经由实现统一维护审计、修订号、时间线与下行事件。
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

    Task<TimelineEntry> AppendTimelineAsync(
        string itemId,
        TimelineAppendRequest request,
        CancellationToken cancellationToken = default);

    Task<PromotionResult> PromoteAsync(
        string noteId,
        PromotionDraft draft,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：v1.1 至 v1.2 的显式、幂等升级能力。</summary>
public interface ISchemaMigrator
{
    Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B1：Core 组合根；应用层仅保存上述接口实例。</summary>
public interface ISiteWindowsCoreFactory
{
    IQueryService OpenReadOnly(string databasePath);

    IItemWriter OpenWriter(string databasePath);

    ISchemaMigrator CreateMigrator(string databasePath);
}
