using SiteWindows.Core.Models;

namespace SiteWindows.Core.Contracts;

/// <summary>冻结于 B0：事项只读查询契约。</summary>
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

/// <summary>冻结于 B0：卷宗时间线只读查询契约。</summary>
public interface ITimelineStore
{
    Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(
        string itemId,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B0：工程进度节点只读查询契约。</summary>
public interface IProgressNodeStore
{
    Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B0：日历四组聚合只读查询契约。</summary>
public interface ICalendarQueryService
{
    Task<CalendarDay> GetCalendarDayAsync(
        DateOnly day,
        CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B0：前端唯一的只读数据能力入口。</summary>
public interface IQueryService : IItemStore, ITimelineStore, IProgressNodeStore, ICalendarQueryService
{
}

/// <summary>冻结于 B0：v1.1 至 v1.2 的显式、幂等升级能力。</summary>
public interface ISchemaMigrator
{
    Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default);
}

/// <summary>冻结于 B0：Core 组合根；应用层仅保存上述接口实例。</summary>
public interface ISiteWindowsCoreFactory
{
    IQueryService OpenReadOnly(string databasePath);

    ISchemaMigrator CreateMigrator(string databasePath);
}
