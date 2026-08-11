using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ReadOnlyQueryTests
{
    [TestMethod]
    public async Task ItemTimelineAndProgressQueries_ReturnContractOrderedRows()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var queries = OpenQueries(database);

        var allItems = await queries.GetAllAsync();
        var taskItems = await queries.GetByTypeAsync("task");
        var openItems = await queries.GetByStatusAsync("未处理");
        var timeline = await queries.GetTimelineAsync("pc-task-a");
        var progressNodes = await queries.GetProgressNodesAsync();

        CollectionAssert.AreEqual(
            new[] { "pc-note-c", "pc-issue-b", "pc-task-a", "pc-task-d" },
            allItems.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "pc-task-a", "pc-task-d" },
            taskItems.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "pc-task-a" },
            openItems.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(new long[] { 10, 11 }, timeline.Select(entry => entry.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "1", "1.1" },
            progressNodes.Select(node => node.Sequence).ToArray());
        Assert.AreEqual(1, progressNodes[0].Locked);
        Assert.AreEqual("2026-08-08T08:10:00+08:00", progressNodes[0].LockedAt);
        Assert.AreEqual("pc", progressNodes[0].LockedBy);
        Assert.AreEqual("2026-08-08T09:00:00+08:00", taskItems[0].RemindAt);
        Assert.AreEqual("任务创建", timeline[0].Content);
    }

    [TestMethod]
    public async Task CalendarQuery_GroupsTimestampEventsByLocalStoredDate()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var calendar = await OpenQueries(database).GetCalendarDayAsync(new DateOnly(2026, 8, 8));

        Assert.AreEqual(new DateOnly(2026, 8, 8), calendar.Day);
        Assert.AreEqual(3, calendar.Created.Count);
        Assert.AreEqual(2, calendar.Closed.Count);
        Assert.AreEqual(2, calendar.Due.Count);
        Assert.AreEqual(2, calendar.Remind.Count);
        CollectionAssert.AreEqual(
            new[] { "pc-task-a", "pc-issue-b", "pc-note-c" },
            calendar.Created.Items.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "pc-task-d", "pc-issue-b" },
            calendar.Closed.Items.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "pc-task-d", "pc-task-a" },
            calendar.Due.Items.Select(item => item.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "pc-task-d", "pc-task-a" },
            calendar.Remind.Items.Select(item => item.Id).ToArray());
    }

    [TestMethod]
    public async Task DailyLogQuery_ReturnsTheSingleLogForItsDate()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO daily_logs(date, front, sections, src_mtime, imported_at)
            VALUES('2026-08-08', '{"weather":"晴"}', '{"现场记录":[]}', 1.0, '2026-08-08T18:00:00+08:00')
            """);

        var log = await OpenQueries(database).GetByDateAsync(new DateOnly(2026, 8, 8));

        Assert.IsNotNull(log);
        Assert.AreEqual("2026-08-08", log.Date);
        Assert.AreEqual("{\"weather\":\"晴\"}", log.Front);
    }

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();

        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, due_at, remind_at,
              next_action, category, severity)
            VALUES(
              $id, $itemType, $text, $createdAt, $updatedAt, $status, $dueAt, $remindAt,
              $nextAction, $category, $severity)
            """,
            ("$id", "pc-task-a"),
            ("$itemType", "task"),
            ("$text", "组织协调会"),
            ("$createdAt", "2026-08-08T08:00:00+08:00"),
            ("$updatedAt", "2026-08-08T08:00:00+08:00"),
            ("$status", "未处理"),
            ("$dueAt", "2026-08-08T17:00:00+08:00"),
            ("$remindAt", "2026-08-08T09:00:00+08:00"),
            ("$nextAction", "通知参会人员"),
            ("$category", ""),
            ("$severity", ""));
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, due_at, closed_at,
              result, category, severity, next_action)
            VALUES(
              $id, 'issue', $text, $createdAt, $updatedAt, '已闭环',
              '2026-08-09T09:00:00+08:00', '2026-08-08T16:00:00+08:00',
              '已整改', '安全', '一般', '复查完成')
            """,
            ("$id", "pc-issue-b"),
            ("$text", "脚手架检查"),
            ("$createdAt", "2026-08-08 10:00:00"),
            ("$updatedAt", "2026-08-08 16:00:00"));
        await database.ExecuteAsync(
            """
            INSERT INTO items(id, item_type, text, created_at, updated_at)
            VALUES('pc-note-c', 'note', '现场记录', '2026-08-08T11:00:00+08:00', '2026-08-08T11:00:00+08:00')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO items(
              id, item_type, text, created_at, updated_at, status, due_at, remind_at,
              closed_at, result, next_action)
            VALUES(
              'pc-task-d', 'task', '已闭环任务', '2026-08-07T08:00:00+08:00',
              '2026-08-08T13:00:00+08:00', '已闭环', '2026-08-08T12:00:00+08:00',
              '2026-08-08T07:00:00+08:00', '2026-08-08T13:00:00+08:00', '已完成', '归档')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO timeline(id, item_id, at, by_end, action, content, event_id)
            VALUES
              (10, 'pc-task-a', '2026-08-08T08:00:00+08:00', 'pc', 'create', '任务创建', 'legacy:pc-fixture:10'),
              (11, 'pc-task-a', '2026-08-08T08:30:00+08:00', 'pc', 'note', '已通知相关人员', 'legacy:pc-fixture:11')
            """);
        await database.ExecuteAsync(
            """
            INSERT INTO progress_nodes(id, sequence, title, updated_at, locked, locked_at, locked_by)
            VALUES
              ('node-2', '1.1', '基础开挖', '2026-08-08T09:00:00+08:00', 0, '', ''),
              ('node-1', '1', '主体工程', '2026-08-08T08:00:00+08:00', 1,
               '2026-08-08T08:10:00+08:00', 'pc')
            """);

        return database;
    }
}
