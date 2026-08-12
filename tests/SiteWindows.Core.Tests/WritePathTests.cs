using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class WritePathTests
{
    [DataTestMethod]
    [DataRow("due_at")]
    [DataRow("remind_at")]
    [DataRow("planned_date")]
    public async Task CreateAsync_NoteWithAnyForbiddenTimeField_Rejects(string field)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var draft = field switch
        {
            "due_at" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                DueAt = "2026-08-10T09:00:00+08:00",
            },
            "remind_at" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                RemindAt = "2026-08-10T09:00:00+08:00",
            },
            "planned_date" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                PlannedDate = "2026-08-10",
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.CreateAsync(draft));

        StringAssert.Contains(exception.Message, field);
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
    }

    [DataTestMethod]
    [DataRow("status", "跟进中")]
    [DataRow("priority", "跟进")]
    [DataRow("result", "已处理")]
    [DataRow("owner", "施工单位")]
    [DataRow("pending_decision", "1")]
    public async Task PatchAsync_NoteForbiddenOrRemovedFields_Rejects(string field, string value)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "原始记录" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { [field] = value })));

        StringAssert.Contains(exception.Message, field);
    }

    [DataTestMethod]
    [DataRow("issue", "due_updated_at")]
    [DataRow("issue", "remind_updated_at")]
    [DataRow("task", "due_updated_at")]
    [DataRow("task", "remind_updated_at")]
    [DataRow("note", "due_updated_at")]
    [DataRow("note", "remind_updated_at")]
    public async Task PatchAsync_DerivedTimestampDirectWrite_RejectsForEveryItemType(
        string itemType,
        string field)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = itemType,
            Text = "测试事项",
        });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            item.Id,
            new ItemPatch(new Dictionary<string, object?> { [field] = "2026-08-08T09:00:00+08:00" })));

        StringAssert.Contains(exception.Message, field);
    }

    [TestMethod]
    public async Task PatchAsync_ClosingWithoutResult_RejectsWithContractMessage()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "待闭环任务" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { ["status"] = "已闭环" })));

        Assert.AreEqual("闭环必须写结果", exception.Message);
    }

    [TestMethod]
    public async Task Issue_DefaultsCategoryAndSeverity_AndRejectsEmptyCategoryOnPatch()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var issue = await writer.CreateAsync(new ItemDraft { ItemType = "issue", Text = "安全问题" });

        Assert.AreEqual("安全", issue.Category);
        Assert.AreEqual("一般", issue.Severity);
        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            issue.Id,
            new ItemPatch(new Dictionary<string, object?> { ["category"] = "" })));
        StringAssert.Contains(exception.Message, "category");

        var invalidCategory = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            issue.Id,
            new ItemPatch(new Dictionary<string, object?> { ["category"] = "待确认" })));
        StringAssert.Contains(invalidCategory.Message, "category");
    }

    [TestMethod]
    public async Task CreateAsync_GeneratesPcIdAndContractDefaults()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "默认值任务",
        });

        Assert.IsTrue(Regex.IsMatch(task.Id, "^pc-\\d{13}-[a-z0-9]{5}$"), task.Id);
        Assert.AreEqual("pc", task.CreatedBy);
        Assert.AreEqual("未处理", task.Status);
        Assert.AreEqual("跟进", task.Priority);
        Assert.AreEqual(1, task.SyncRev);
        StringAssert.EndsWith(task.CreatedAt, "+08:00");
    }

    [TestMethod]
    public async Task PatchAsync_TaskWithInvalidStatus_Rejects()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "状态校验" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { ["status"] = "DONE" })));

        StringAssert.Contains(exception.Message, "status");
    }

    [TestMethod]
    public async Task PatchAsync_DueChange_RefreshesDerivedTimestampAndNeverLetsCallerSetIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "排期任务",
            DueAt = "2026-08-09T09:00:00+08:00",
        });
        await database.ExecuteAsync(
            "UPDATE items SET due_updated_at='old-stamp' WHERE id=$id",
            ("$id", task.Id));

        var changed = await writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["due_at"] = "2026-08-10T09:00:00+08:00",
            }));

        Assert.AreEqual("2026-08-10T09:00:00+08:00", changed.DueAt);
        Assert.AreNotEqual("old-stamp", changed.DueUpdatedAt);
        StringAssert.EndsWith(changed.DueUpdatedAt, "+08:00");
    }

    [TestMethod]
    public async Task PatchAsync_RemindChange_RefreshesItsDerivedTimestamp()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "提醒任务",
            RemindAt = "2026-08-09T08:00:00+08:00",
        });
        await database.ExecuteAsync(
            "UPDATE items SET remind_updated_at='old-remind-stamp' WHERE id=$id",
            ("$id", task.Id));

        var changed = await writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["remind_at"] = "2026-08-10T08:00:00+08:00",
            }));

        Assert.AreEqual("2026-08-10T08:00:00+08:00", changed.RemindAt);
        Assert.AreNotEqual("old-remind-stamp", changed.RemindUpdatedAt);
        StringAssert.EndsWith(changed.RemindUpdatedAt, "+08:00");
    }

    [TestMethod]
    public async Task PatchAsync_ValidNextSteps_ReplacesTheWholeChecklist()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "Checklist task" });

        var changed = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["next_steps"] = "[{\"text\":\"First step\",\"done\":0,\"done_at\":\"\"}]",
        }));

        using var document = JsonDocument.Parse(changed.NextSteps);
        Assert.AreEqual(1, document.RootElement.GetArrayLength());
        Assert.AreEqual("First step", document.RootElement[0].GetProperty("text").GetString());
        Assert.AreEqual(0, document.RootElement[0].GetProperty("done").GetInt32());
        Assert.AreEqual("", document.RootElement[0].GetProperty("done_at").GetString());
    }

    [TestMethod]
    public async Task PatchAsync_TextAppendsTimelineAndPreservesOriginalText()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "原始原文" });

        var changed = await writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["text"] = "补充文字" }));
        var timeline = await queries.GetTimelineAsync(note.Id);

        Assert.AreEqual("原始原文", changed.Text);
        CollectionAssert.AreEqual(new[] { "create", "append_text" }, timeline.Select(entry => entry.Action).ToArray());
        Assert.AreEqual("补充文字", timeline[^1].Content);
    }

    [TestMethod]
    public async Task AppendTimelineAsync_RejectsActionOutsideTheContractVocabulary()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "动作词表" });

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.AppendTimelineAsync(
            task.Id,
            new TimelineAppendRequest("remind", "不在时间线动作词表内")));
    }

    [TestMethod]
    public async Task PromoteAsync_CreatesBackLinkedTaskAndMakesSourceNoteIrreversible()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var note = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            Text = "需升级的原文",
            Photos = "[\"photo/a.jpg\"]",
            Tags = "[\"协调\"]",
            SiteArea = "主厂房",
            LinkedNode = "1.1",
            OriginRef = "sj-source-note",
        });

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["item_type"] = "task" })));

        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-12T09:00:00+08:00",
            Priority = "督办",
            NextAction = "联系施工单位",
            BizType = "进度",
        });

        Assert.AreEqual(1, promotion.SourceNote.Archived);
        Assert.AreEqual(promotion.Task.Id, promotion.SourceNote.PromotedTo);
        Assert.AreEqual(note.Id, promotion.Task.PromotedFrom);
        Assert.AreEqual(note.Text, promotion.Task.Text);
        Assert.AreEqual(note.Photos, promotion.Task.Photos);
        Assert.AreEqual("未处理", promotion.Task.Status);
        Assert.AreEqual("", promotion.Task.OriginRef);
        var promoteOutbox = (await database.GetOutboxAsync()).Single(row => row.Event == "promote");
        Assert.AreEqual(promotion.Task.Id, promoteOutbox.ItemId);
        AssertPayload(promoteOutbox.Payload, new Dictionary<string, string>
        {
            ["from_note"] = note.OriginRef,
            ["text"] = note.Text,
            ["due_at"] = promotion.Task.DueAt,
        });
        var taskTimeline = await queries.GetTimelineAsync(promotion.Task.Id);
        Assert.AreEqual("create", taskTimeline[0].Action);
        Assert.AreEqual(note.Text, taskTimeline[0].Content);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PromoteAsync(note.Id, new PromotionDraft()));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["site_area"] = "不可修改" })));
    }

    [TestMethod]
    public async Task Writer_ProducesFiveOutboxEventsWithProtocolPayloads()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var newPcTask = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑新建任务",
        });
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "同步任务",
            DueAt = "2026-08-10T10:00:00+08:00",
            RemindAt = "2026-08-10T08:00:00+08:00",
            OriginRef = "sj-origin-1",
        });
        var dueChanged = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-11T10:00:00+08:00",
        }));
        var remindChanged = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "2026-08-11T08:00:00+08:00",
        }));
        var closed = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "已闭环",
            ["result"] = "已完成复查",
        }));
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "升级来源" });
        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-13T10:00:00+08:00",
        });

        var rows = await database.GetOutboxAsync();
        CollectionAssert.AreEquivalent(
            new[] { "create", "due", "remind", "close", "promote" },
            rows.Select(row => row.Event).Distinct().ToArray());

        var create = rows.Single(row => row.Event == "create");
        Assert.AreEqual(newPcTask.Id, create.ItemId);
        AssertPayload(create.Payload, new Dictionary<string, string>
        {
            ["text"] = newPcTask.Text,
            ["item_type"] = "task",
            ["due_at"] = newPcTask.DueAt,
            ["remind_at"] = newPcTask.RemindAt,
        });
        var due = rows.Last(row => row.Event == "due");
        Assert.AreEqual(task.OriginRef, due.ItemId);
        AssertPayload(due.Payload, new Dictionary<string, string>
        {
            ["due_at"] = dueChanged.DueAt,
            ["due_updated_at"] = dueChanged.DueUpdatedAt,
        });
        var remind = rows.Last(row => row.Event == "remind");
        Assert.AreEqual(task.OriginRef, remind.ItemId);
        AssertPayload(remind.Payload, new Dictionary<string, string>
        {
            ["remind_at"] = remindChanged.RemindAt,
            ["remind_updated_at"] = remindChanged.RemindUpdatedAt,
        });
        var close = rows.Single(row => row.Event == "close");
        Assert.AreEqual(task.OriginRef, close.ItemId);
        AssertPayload(close.Payload, new Dictionary<string, string>
        {
            ["closed_at"] = closed.ClosedAt,
            ["result"] = "已完成复查",
        });
        var promote = rows.Single(row => row.Event == "promote");
        Assert.AreEqual(promotion.Task.Id, promote.ItemId);
        AssertPayload(promote.Payload, new Dictionary<string, string>
        {
            ["from_note"] = note.Id,
            ["text"] = note.Text,
            ["due_at"] = promotion.Task.DueAt,
        });
    }

    [TestMethod]
    public async Task CreateAsync_ClosedTaskQueuesCreateThenCloseForTheSameDownlinkTarget()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "新建即闭环任务",
            DueAt = "2026-08-10T10:00:00+08:00",
            Status = "已闭环",
            Result = "无需继续办理",
        });

        var rows = await database.GetOutboxAsync();
        CollectionAssert.AreEqual(new[] { "create", "close" }, rows.Select(row => row.Event).ToArray());
        Assert.AreEqual(task.Id, rows[0].ItemId);
        Assert.AreEqual(task.Id, rows[1].ItemId);
        AssertPayload(rows[1].Payload, new Dictionary<string, string>
        {
            ["closed_at"] = task.ClosedAt,
            ["result"] = task.Result,
        });
    }

    [TestMethod]
    public async Task Writer_ProducesAuditAndTimelineForEachWrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "审计任务" });

        await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["site_area"] = "拌和楼",
        }));
        await writer.AppendTimelineAsync(task.Id, new TimelineAppendRequest("note", "补充说明"));

        var item = (await queries.GetAllAsync()).Single(current => current.Id == task.Id);
        var timeline = await queries.GetTimelineAsync(task.Id);
        Assert.AreEqual(3, item.SyncRev);
        Assert.AreEqual(3, timeline.Count);
        Assert.AreEqual(3L, await database.GetCountAsync("edit_log"));
        Assert.IsTrue(timeline.All(entry => entry.ByEnd == "pc"));
        Assert.IsTrue((await database.GetEditLogsAsync()).All(log => log.Source == "win"));

        var auditBatches = await ReadDistinctTextAsync(database, "SELECT DISTINCT batch_id FROM edit_log ORDER BY batch_id");
        var replicationBatches = await ReadDistinctTextAsync(database, "SELECT DISTINCT batch_id FROM replication_ops ORDER BY batch_id");
        Assert.AreEqual(3, auditBatches.Count, "三个本地写事务的审计批次必须各自非空且稳定。");
        Assert.IsTrue(auditBatches.All(batch => !string.IsNullOrWhiteSpace(batch)));
        CollectionAssert.AreEqual(replicationBatches, auditBatches, "每个 ItemWriter 审计批次必须与同一事务的复制批一致。");
    }

    [TestMethod]
    public async Task PatchAsync_ClosingClearsPendingDecisionAndLeavesAuditTrail()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "待决策任务" });
        await database.ExecuteAsync("UPDATE items SET pending_decision=1 WHERE id=$id", ("$id", task.Id));

        var closed = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "已闭环",
            ["result"] = "已形成结论",
        }));

        Assert.AreEqual(0, closed.PendingDecision);
        var timeline = await queries.GetTimelineAsync(task.Id);
        StringAssert.Contains(timeline.Single(entry => entry.Action == "status").Content, "已清除待决策标记");
        var pendingAudit = (await database.GetEditLogsAsync())
            .Single(log => log.Field == "pending_decision");
        Assert.AreEqual("win", pendingAudit.Source);
        Assert.AreEqual("1", pendingAudit.OldValue);
        Assert.AreEqual("0", pendingAudit.NewValue);
    }

    [TestMethod]
    public async Task Writer_SerializesConcurrentWritesWhileReadersRemainAvailable()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "并发写入任务" });

        var writes = Enumerable.Range(1, 6)
            .Select(index => writer.AppendTimelineAsync(task.Id, new TimelineAppendRequest("note", $"补充 {index}")));
        var reads = Enumerable.Range(1, 6).Select(_ => queries.GetAllAsync());
        await Task.WhenAll(writes.Cast<Task>().Concat(reads));

        var current = (await queries.GetAllAsync()).Single(item => item.Id == task.Id);
        var timeline = await queries.GetTimelineAsync(task.Id);
        Assert.AreEqual(7, current.SyncRev);
        Assert.AreEqual(7, timeline.Count);
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<List<string>> ReadDistinctTextAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static void AssertPayload(string payload, IReadOnlyDictionary<string, string> expected)
    {
        using var document = JsonDocument.Parse(payload);
        var actual = document.RootElement;
        Assert.AreEqual(expected.Count, actual.EnumerateObject().Count());
        foreach (var (name, expectedValue) in expected)
        {
            Assert.IsTrue(actual.TryGetProperty(name, out var property), $"Missing payload field: {name}");
            Assert.AreEqual(expectedValue, property.GetString(), $"Unexpected payload field: {name}");
        }
    }
}
