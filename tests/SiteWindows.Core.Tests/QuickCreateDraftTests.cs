using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// CR-B10 P3：列表底部输入行「回车即建」用的草稿，Core 必须收得下。
/// 这条路径是新写的，探针里没建成功——先在 Core 这一层把草稿形状钉死，排除是 Core 拒收。
/// 草稿字段与 <c>MainViewModel.QuickCreateAsync</c> 一一对应，改那边必须同时改这里。
/// </summary>
[TestClass]
public sealed class QuickCreateDraftTests
{
    [TestMethod]
    public async Task WorkTaskDraft_FromQuickCreate_IsAccepted()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var created = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "WORK_TASK",
            ItemType = "task",
            Text = "行内新建的待办",
            CanonicalStatus = "OPEN",
            Status = "未处理",
            Priority = "跟进",
        });

        Assert.AreEqual("行内新建的待办", created.Text);
        Assert.AreEqual("WORK_TASK", created.CanonicalType);
        Assert.AreEqual("未处理", created.Status);
    }

    /// <summary>
    /// 今日页那一条另带截止（当天 00:00，见 <c>MainViewModel.QuickCreateAsync</c> 的 dueToday）。
    /// 今日页只渲染逾期 / 今天到期两组，截止原样存下来是"新建的东西看得见"的前提。
    /// </summary>
    [TestMethod]
    public async Task WorkTaskDraft_WithTodayDue_KeepsTheDueVerbatim()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        const string due = "2026-08-18T00:00:00.000+08:00";

        var created = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "WORK_TASK",
            ItemType = "task",
            Text = "今日页行内新建",
            CanonicalStatus = "OPEN",
            Status = "未处理",
            Priority = "跟进",
            DueAt = due,
        });

        Assert.AreEqual(due, created.DueAt, "截止必须原样落库——被改写或抹掉，今日页就又看不见它了。");
    }

    [TestMethod]
    public async Task WorkNoteDraft_FromQuickCreate_IsAccepted()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var created = await writer.CreateAsync(new ItemDraft
        {
            CanonicalType = "WORK_NOTE",
            ItemType = "note",
            Text = "行内新建的记录",
        });

        Assert.AreEqual("行内新建的记录", created.Text);
        Assert.AreEqual("WORK_NOTE", created.CanonicalType);
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
