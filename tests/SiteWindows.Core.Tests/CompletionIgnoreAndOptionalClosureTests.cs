using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// CR-100（用户 2026-08-17：「闭环也不必必须输入闭环情况」「待补全那块也加一个可以不补全的选项」）。
/// </summary>
[TestClass]
public sealed class CompletionIgnoreAndOptionalClosureTests
{
    [TestMethod]
    public async Task CloseAsync_BlankResultFallsBackToTheDefaultTextInBothModes()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        foreach (var mode in new[] { CloseMode.Normal, CloseMode.Terminate })
        {
            var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = $"blank-{mode}" });

            var closed = await writer.CloseAsync(item.Id, "   ", mode);

            Assert.AreEqual("已闭环", closed.Result, $"{mode}：留空必须落默认文案，而不是空字符串。");
            Assert.AreEqual("已闭环", closed.Status);
            Assert.AreEqual("DONE", closed.CanonicalStatus);
        }
    }

    [TestMethod]
    public async Task CloseAsync_KeepsAnExplicitResultVerbatim()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "explicit" });

        var closed = await writer.CloseAsync(item.Id, "  已协调解决  ", CloseMode.Normal);

        Assert.AreEqual("  已协调解决  ", closed.Result, "有说明就原样留着，默认文案只在留空时兜底。");
    }

    /// <summary>
    /// 「不补全」只动本地列：不抬 sync_rev、不改 updated_at_ms，也不进 outbox——
    /// 手机端根本没有待补全这个概念，让它触发一次上行是纯粹的噪音。
    /// </summary>
    [TestMethod]
    public async Task SetCompletionIgnored_TogglesLocallyWithoutTouchingSyncState()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "ignore me" });
        Assert.AreEqual(0, item.CompletionIgnored);
        // 基线取「创建之后」——CreateAsync 本身会排一条 create 事件，那与本用例无关。
        var outboxBefore = (await database.GetOutboxAsync()).Count;

        var ignored = await writer.SetCompletionIgnoredAsync(item.Id, true);

        Assert.AreEqual(1, ignored.CompletionIgnored);
        Assert.AreEqual(item.SyncRev, ignored.SyncRev, "本地 UI 状态不得抬高同步版本。");
        Assert.AreEqual(item.UpdatedAtMillis, ignored.UpdatedAtMillis);
        Assert.AreEqual(outboxBefore, (await database.GetOutboxAsync()).Count, "不得新增下行事件。");

        var restored = await writer.SetCompletionIgnoredAsync(item.Id, false);
        Assert.AreEqual(0, restored.CompletionIgnored, "撤销必须能把它放回队列。");

        var repeat = await writer.SetCompletionIgnoredAsync(item.Id, false);
        Assert.AreEqual(0, repeat.CompletionIgnored, "同值重复调用是幂等 no-op。");
    }

    [TestMethod]
    public async Task CompletionIgnored_IsNotPartOfTheReplicationSurface()
    {
        await Task.CompletedTask;
        Assert.IsFalse(
            SiteWindows.Core.Internal.ItemSurface.ReplicatedFields.Contains("completion_ignored"),
            "待补全豁免是电脑端本地状态，进复制面就会污染手机端。");
        CollectionAssert.Contains(
            SiteWindows.Core.Internal.ItemSurface.AllColumns.ToArray(),
            "completion_ignored");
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
