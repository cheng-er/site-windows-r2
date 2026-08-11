using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class ReminderDispatcherTests
{
    [TestMethod]
    public async Task DispatchAsync_WhenAllSucceed_ReportsAllShown()
    {
        var shown = new List<string>();
        var marked = new List<string>();
        var dispatcher = new ReminderDispatcher(
            candidate => shown.Add(candidate.ItemId),
            async (candidate, _) => marked.Add(candidate.ItemId));

        var report = await dispatcher.DispatchAsync(
            [C("a"), C("b"), C("c")]);

        Assert.AreEqual(3, report.Outcomes.Count);
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Status == ReminderItemStatus.Shown));
        Assert.AreEqual(3, report.ShownCount);
        Assert.IsFalse(report.HasFailures);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, shown);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, marked);
    }

    [TestMethod]
    public async Task DispatchAsync_WhenShowThrows_SkipsMarkFiredAndContinues()
    {
        var shown = new List<string>();
        var marked = new List<string>();
        var dispatcher = new ReminderDispatcher(
            candidate =>
            {
                shown.Add(candidate.ItemId);
                if (candidate.ItemId == "b") throw new InvalidOperationException("弹窗炸了");
            },
            async (candidate, _) => marked.Add(candidate.ItemId));

        var report = await dispatcher.DispatchAsync(
            [C("a"), C("b"), C("c")]);

        CollectionAssert.AreEqual(
            new[] { ReminderItemStatus.Shown, ReminderItemStatus.ShowFailed, ReminderItemStatus.Shown },
            report.Outcomes.Select(outcome => outcome.Status).ToList());
        Assert.IsFalse(marked.Contains("b"), "弹窗失败的条目不得记账。");
        CollectionAssert.AreEqual(new[] { "a", "c" }, marked);
        StringAssert.Contains(report.Outcomes[1].Detail, "弹窗炸了");
    }

    [TestMethod]
    public async Task DispatchAsync_WhenMarkFiredThrows_StillReportsShownAttemptAndContinues()
    {
        var shown = new List<string>();
        var marked = new List<string>();
        var dispatcher = new ReminderDispatcher(
            candidate => shown.Add(candidate.ItemId),
            async (candidate, _) =>
            {
                marked.Add(candidate.ItemId);
                if (candidate.ItemId == "b") throw new InvalidOperationException("记账炸了");
            });

        var report = await dispatcher.DispatchAsync(
            [C("a"), C("b"), C("c")]);

        CollectionAssert.AreEqual(
            new[] { ReminderItemStatus.Shown, ReminderItemStatus.MarkFailed, ReminderItemStatus.Shown },
            report.Outcomes.Select(outcome => outcome.Status).ToList());
        Assert.IsTrue(shown.Contains("b"), "记账失败时弹窗已发生，必须与弹窗失败可区分。");
        StringAssert.Contains(report.Outcomes[1].Detail, "记账炸了");
    }

    [TestMethod]
    public async Task DispatchAsync_WithTwoPoisonItems_StillProcessesEveryCandidate()
    {
        var shown = new List<string>();
        var marked = new List<string>();
        var dispatcher = new ReminderDispatcher(
            candidate =>
            {
                shown.Add(candidate.ItemId);
                if (candidate.ItemId is "b" or "d") throw new InvalidOperationException("毒弹窗");
            },
            async (candidate, _) => marked.Add(candidate.ItemId));

        var report = await dispatcher.DispatchAsync(
            [C("a"), C("b"), C("c"), C("d"), C("e")]);

        Assert.AreEqual(5, report.Outcomes.Count);
        CollectionAssert.AreEqual(
            new[] { "a", "b", "c", "d", "e" },
            report.Outcomes.Select(outcome => outcome.ItemId).ToList());
        Assert.AreEqual(3, report.ShownCount);
        Assert.AreEqual(2, report.Outcomes.Count(outcome => outcome.Status == ReminderItemStatus.ShowFailed));
        CollectionAssert.AreEqual(new[] { "a", "c", "e" }, marked);
    }

    [TestMethod]
    public async Task DispatchAsync_WhenAlreadyCancelled_SkipsEverythingAndCallsNothing()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var shown = 0;
        var marked = 0;
        var dispatcher = new ReminderDispatcher(
            _ => shown++,
            async (_, _) => marked++);

        var report = await dispatcher.DispatchAsync(
            [C("a"), C("b")],
            cancelled.Token);

        Assert.AreEqual(2, report.Outcomes.Count);
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Status == ReminderItemStatus.Skipped));
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Detail == "已取消"));
        Assert.AreEqual(0, shown, "取消后不得调用弹窗。");
        Assert.AreEqual(0, marked, "取消后不得调用记账。");
    }

    [TestMethod]
    public void Report_SummaryNamesFailingItemsAndCounts()
    {
        var report = new ReminderDispatchReport(
        [
            new ReminderItemOutcome("a", ReminderKind.Due, ReminderItemStatus.Shown),
            new ReminderItemOutcome("b", ReminderKind.Due, ReminderItemStatus.ShowFailed, "弹窗炸了"),
            new ReminderItemOutcome("c", ReminderKind.Remind, ReminderItemStatus.MarkFailed, "记账炸了"),
        ]);

        Assert.AreEqual(2, report.Failures.Count);
        CollectionAssert.AreEqual(
            new[] { "b", "c" },
            report.Failures.Select(f => f.ItemId).ToList());
        StringAssert.Contains(report.Summary, "共 3 条");
        StringAssert.Contains(report.Summary, "成功 1 条");
        StringAssert.Contains(report.Summary, "b(弹窗失败:弹窗炸了)");
        StringAssert.Contains(report.Summary, "c(记账失败:记账炸了)");
    }

    private static ReminderCandidate C(string id) =>
        new(id, ReminderKind.Due, "2026-08-10T09:00:00+08:00", "到期", $"事项 {id}");
}
