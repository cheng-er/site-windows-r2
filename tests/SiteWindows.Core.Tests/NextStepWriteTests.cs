using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class NextStepWriteTests
{
    [TestMethod]
    public async Task PatchAsync_RejectsEveryInvalidNextStepsShape()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "validation" });

        foreach (var invalid in new[]
                 {
                     "{}",
                     "[{\"text\":\"\",\"done\":0,\"done_at\":\"\"}]",
                     "[{\"text\":\"missing done\",\"done_at\":\"\"}]",
                     "[{\"text\":\"bad done\",\"done\":2,\"done_at\":\"\"}]",
                     "[{\"text\":\"missing stamp\",\"done\":0}]",
                     "[{\"text\":\"completed\",\"done\":1,\"done_at\":\"\"}]",
                     "[{\"text\":\"blank stamp\",\"done\":0,\"done_at\":\"   \"}]",
                     "[{\"text\":\"bad stamp\",\"done\":1,\"done_at\":\"not-a-time\"}]",
                 })
        {
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
                task.Id,
                new ItemPatch(new Dictionary<string, object?> { ["next_steps"] = invalid })));
        }

        Assert.AreEqual("[]", (await OpenQueries(database).GetAllAsync()).Single().NextSteps);
    }

    [TestMethod]
    public async Task PatchAsync_NoteWithNextSteps_Rejects()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "note" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["next_steps"] = "[{\"text\":\"must promote\",\"done\":0,\"done_at\":\"\"}]",
            })));

        StringAssert.Contains(exception.Message, "next_steps");
    }

    [TestMethod]
    public async Task SetStepDoneAsync_TogglesOneStepSetsStampAndAudits()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "toggle" });
        var patched = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["next_steps"] = "[{\"text\":\"First\",\"done\":0,\"done_at\":\"\"},{\"text\":\"Second\",\"done\":0,\"done_at\":\"\"}]",
        }));
        var checklistLogsBeforeToggle = (await database.GetEditLogsAsync())
            .Count(log => log.Source == "win" && log.Field == "next_steps");

        var completed = await writer.SetStepDoneAsync(task.Id, 0, done: true);
        var reopened = await writer.SetStepDoneAsync(task.Id, 0, done: false);

        using var completedDocument = JsonDocument.Parse(completed.NextSteps);
        Assert.AreEqual(1, completedDocument.RootElement[0].GetProperty("done").GetInt32());
        StringAssert.EndsWith(completedDocument.RootElement[0].GetProperty("done_at").GetString()!, "+08:00");
        using var reopenedDocument = JsonDocument.Parse(reopened.NextSteps);
        Assert.AreEqual(0, reopenedDocument.RootElement[0].GetProperty("done").GetInt32());
        Assert.AreEqual("", reopenedDocument.RootElement[0].GetProperty("done_at").GetString());
        Assert.AreEqual(patched.SyncRev + 2, reopened.SyncRev);

        var timeline = await queries.GetTimelineAsync(task.Id);
        CollectionAssert.AreEqual(
            new[] { "下一步完成：First（1/2）", "取消勾选：First" },
            timeline.Where(entry => entry.Action == "note").Select(entry => entry.Content).TakeLast(2).ToArray());
        var logs = await database.GetEditLogsAsync();
        Assert.AreEqual(
            checklistLogsBeforeToggle + 2,
            logs.Count(log => log.Source == "win" && log.Field == "next_steps"));
    }

    [TestMethod]
    public async Task CloseAsync_NormalAndPatchCloseRejectUnfinishedSteps_TerminateRecordsTheReason()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "close" });
        // CR-100（用户 2026-08-17）：闭环说明不再必填。留空不再抛错，落默认文案「已闭环」，
        // 「已闭环行必须有 result」这条不变量由写入口补上而不是把人拦下来。
        var blankResultClose = await writer.CloseAsync(task.Id, "", CloseMode.Terminate);
        Assert.AreEqual("已闭环", blankResultClose.Result);
        Assert.AreEqual("已闭环", blankResultClose.Status);

        task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "close" });
        await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["next_steps"] = "[{\"text\":\"done\",\"done\":1,\"done_at\":\"2026-08-08T09:00:00+08:00\"},{\"text\":\"open\",\"done\":0,\"done_at\":\"\"}]",
        }));
        await database.ExecuteAsync("UPDATE items SET pending_decision=1 WHERE id=$id", ("$id", task.Id));

        var patchException = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["status"] = "已闭环",
                ["result"] = "normal close",
            })));
        StringAssert.Contains(patchException.Message, "CloseAsync",
            "普通 PATCH 不能绕过闭环约束；未完成下一步的校验属于 CloseAsync 契约。");
        var normalException = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.CloseAsync(
            task.Id,
            "normal close",
            CloseMode.Normal));
        Assert.AreEqual("还有 1 条下一步未完成", normalException.Message);

        var closed = await writer.CloseAsync(task.Id, "terminate", CloseMode.Terminate);

        Assert.AreEqual("已闭环", closed.Status);
        Assert.AreEqual("terminate", closed.Result);
        Assert.AreEqual(0, closed.PendingDecision);
        var timeline = await queries.GetTimelineAsync(task.Id);
        Assert.AreEqual("终止闭环（含 1 条未完成下一步）", timeline[^1].Content);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { ["next_steps"] = "[]" })));
        var logs = await database.GetEditLogsAsync();
        Assert.IsTrue(logs.Any(log => log.Source == "win" && log.Field == "pending_decision" && log.NewValue == "0"));
    }

    [TestMethod]
    public async Task CloseAsync_NormalKeepsLegacySingleNextActionBehaviorWhenChecklistIsEmpty()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "legacy",
            NextAction = "single legacy next action",
        });

        var closed = await writer.CloseAsync(task.Id, "done", CloseMode.Normal);

        Assert.AreEqual("[]", closed.NextSteps);
        Assert.AreEqual("已闭环", closed.Status);
        Assert.AreEqual("single legacy next action", closed.NextAction);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["next_steps"] = "[{\"text\":\"late\",\"done\":0,\"done_at\":\"\"}]",
            })));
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
}
