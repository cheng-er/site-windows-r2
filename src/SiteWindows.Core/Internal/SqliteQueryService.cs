using System.Globalization;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteQueryService(SqliteConnectionFactory connections) : IQueryService
{
    private const string ItemSelect = """
        SELECT id, item_type, text, photos, created_at, created_by, site_area, linked_node,
               tags, updated_at, status, due_at, due_updated_at, remind_at, remind_updated_at,
               priority, owner, assigner, next_action, next_steps, needs_report, result, closed_at,
               closed_by, category, severity, rectify_photos, biz_type, source_kind,
               planned_date, archived, promoted_to, promoted_from, pending_decision,
               origin_ref, sync_rev
        FROM items
        """;

    public async Task<IReadOnlyList<SiteItem>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        return await ReadItemsAsync(
            connection,
            $"{ItemSelect} ORDER BY replace(substr(created_at, 1, 19), 'T', ' ') DESC, id DESC",
            configure: null,
            cancellationToken);
    }

    public async Task<IReadOnlyList<SiteItem>> GetByTypeAsync(
        string itemType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemType);

        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        return await ReadItemsAsync(
            connection,
            $"{ItemSelect} WHERE item_type=$itemType ORDER BY replace(substr(created_at, 1, 19), 'T', ' ') DESC, id DESC",
            command => command.Parameters.AddWithValue("$itemType", itemType),
            cancellationToken);
    }

    public async Task<IReadOnlyList<SiteItem>> GetByStatusAsync(
        string status,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);

        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        return await ReadItemsAsync(
            connection,
            $"{ItemSelect} WHERE status=$status ORDER BY replace(substr(created_at, 1, 19), 'T', ' ') DESC, id DESC",
            command => command.Parameters.AddWithValue("$status", status),
            cancellationToken);
    }

    public async Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, item_id, at, by_end, action, content, event_id
            FROM timeline
            WHERE item_id=$itemId
            ORDER BY replace(substr(at, 1, 19), 'T', ' ') ASC, id ASC
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<TimelineEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(ReadTimelineEntry(reader));
        }

        return entries;
    }

    public async Task<IReadOnlyList<ProgressNode>> GetProgressNodesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, sequence, title, level1, unit, workface, hierarchy, is_summary,
                   is_leaf, status, planned_start, target_finish, latest_progress,
                   actual_finish_date, updated_at, delay_reason, impact_assessment,
                   recovery_action, delay_note, needs_report, gantt, source,
                   locked, locked_at, locked_by, plan_generation_id
            FROM progress_nodes
            ORDER BY sequence ASC, id ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var nodes = new List<ProgressNode>();
        while (await reader.ReadAsync(cancellationToken))
        {
            nodes.Add(ReadProgressNode(reader));
        }

        return nodes;
    }

    public async Task<CalendarDay> GetCalendarDayAsync(
        DateOnly day,
        CancellationToken cancellationToken = default)
    {
        var localDay = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);

        // Calendar groups are timestamp-event projections. Historical due/remind events retain
        // closed items so the caller can render an auditable calendar using each item's Status.
        var created = await ReadItemsAsync(
            connection,
            $"{ItemSelect} WHERE substr(created_at, 1, 10)=$day ORDER BY replace(substr(created_at, 1, 19), 'T', ' ') ASC, id ASC",
            command => command.Parameters.AddWithValue("$day", localDay),
            cancellationToken);
        var closed = await ReadItemsAsync(
            connection,
            $"{ItemSelect} WHERE substr(closed_at, 1, 10)=$day ORDER BY replace(substr(closed_at, 1, 19), 'T', ' ') ASC, id ASC",
            command => command.Parameters.AddWithValue("$day", localDay),
            cancellationToken);
        var due = await ReadItemsAsync(
            connection,
            ItemSelect + """

            WHERE item_type IN ('issue', 'task')
              AND due_at<>''
              AND substr(due_at, 1, 10)=$day
            ORDER BY replace(substr(due_at, 1, 19), 'T', ' ') ASC, id ASC
            """,
            command => command.Parameters.AddWithValue("$day", localDay),
            cancellationToken);
        var remind = await ReadItemsAsync(
            connection,
            ItemSelect + """

            WHERE item_type IN ('issue', 'task')
              AND remind_at<>''
              AND substr(remind_at, 1, 10)=$day
            ORDER BY replace(substr(remind_at, 1, 19), 'T', ' ') ASC, id ASC
            """,
            command => command.Parameters.AddWithValue("$day", localDay),
            cancellationToken);

        return new CalendarDay(
            day,
            new CalendarItemGroup(created),
            new CalendarItemGroup(closed),
            new CalendarItemGroup(due),
            new CalendarItemGroup(remind));
    }

    public async Task<DailyLog?> GetByDateAsync(
        DateOnly day,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT date, front, sections, src_mtime, imported_at
            FROM daily_logs
            WHERE date=$date
            """;
        command.Parameters.AddWithValue("$date", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DailyLog
        {
            Date = GetString(reader, 0),
            Front = GetString(reader, 1),
            Sections = GetString(reader, 2),
            SourceModifiedTime = reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
            ImportedAt = GetString(reader, 4),
        };
    }

    private static async Task<IReadOnlyList<SiteItem>> ReadItemsAsync(
        SqliteConnection connection,
        string sql,
        Action<SqliteCommand>? configure,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<SiteItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadSiteItem(reader));
        }

        return items;
    }

    private static SiteItem ReadSiteItem(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        ItemType = GetString(reader, 1),
        Text = GetString(reader, 2),
        Photos = GetString(reader, 3),
        CreatedAt = GetString(reader, 4),
        CreatedBy = GetString(reader, 5),
        SiteArea = GetString(reader, 6),
        LinkedNode = GetString(reader, 7),
        Tags = GetString(reader, 8),
        UpdatedAt = GetString(reader, 9),
        Status = GetString(reader, 10),
        DueAt = GetString(reader, 11),
        DueUpdatedAt = GetString(reader, 12),
        RemindAt = GetString(reader, 13),
        RemindUpdatedAt = GetString(reader, 14),
        Priority = GetString(reader, 15),
        Owner = GetString(reader, 16),
        Assigner = GetString(reader, 17),
        NextAction = GetString(reader, 18),
        NextSteps = GetString(reader, 19),
        NeedsReport = GetInt32(reader, 20),
        Result = GetString(reader, 21),
        ClosedAt = GetString(reader, 22),
        ClosedBy = GetString(reader, 23),
        Category = GetString(reader, 24),
        Severity = GetString(reader, 25),
        RectifyPhotos = GetString(reader, 26),
        BizType = GetString(reader, 27),
        SourceKind = GetString(reader, 28),
        PlannedDate = GetString(reader, 29),
        Archived = GetInt32(reader, 30),
        PromotedTo = GetString(reader, 31),
        PromotedFrom = GetString(reader, 32),
        PendingDecision = GetInt32(reader, 33),
        OriginRef = GetString(reader, 34),
        SyncRev = GetInt32(reader, 35),
    };

    private static TimelineEntry ReadTimelineEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        ItemId = GetString(reader, 1),
        At = GetString(reader, 2),
        ByEnd = GetString(reader, 3),
        Action = GetString(reader, 4),
        Content = GetString(reader, 5),
        EventId = GetString(reader, 6),
    };

    private static ProgressNode ReadProgressNode(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        Sequence = GetString(reader, 1),
        Title = GetString(reader, 2),
        Level1 = GetString(reader, 3),
        Unit = GetString(reader, 4),
        Workface = GetString(reader, 5),
        Hierarchy = GetString(reader, 6),
        IsSummary = GetInt32(reader, 7),
        IsLeaf = GetInt32(reader, 8),
        Status = GetString(reader, 9),
        PlannedStart = GetString(reader, 10),
        TargetFinish = GetString(reader, 11),
        LatestProgress = GetString(reader, 12),
        ActualFinishDate = GetString(reader, 13),
        UpdatedAt = GetString(reader, 14),
        DelayReason = GetString(reader, 15),
        ImpactAssessment = GetString(reader, 16),
        RecoveryAction = GetString(reader, 17),
        DelayNote = GetString(reader, 18),
        NeedsReport = GetInt32(reader, 19),
        Gantt = GetString(reader, 20),
        Source = GetString(reader, 21),
        Locked = GetInt32(reader, 22),
        LockedAt = GetString(reader, 23),
        LockedBy = GetString(reader, 24),
        PlanGenerationId = GetString(reader, 25),
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private static int GetInt32(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetInt64(ordinal));
}
