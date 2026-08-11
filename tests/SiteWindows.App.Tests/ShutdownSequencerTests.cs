using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class ShutdownSequencerTests
{
    [TestMethod]
    public async Task RunAsync_WhenAllStepsComplete_ReportsCompletedAndNoForce()
    {
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromSeconds(2),
            totalBudget: TimeSpan.FromSeconds(5));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("步一", _ => Task.CompletedTask),
            new ShutdownStep("步二", _ => Task.CompletedTask),
        ]);

        Assert.AreEqual(2, report.Outcomes.Count);
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Status == ShutdownStepStatus.Completed));
        Assert.IsFalse(report.ForceRequired);
        Assert.AreEqual(0, report.Unfinished.Count);
    }

    [TestMethod]
    public async Task RunAsync_WhenStepHangs_ReportsTimedOutAndRequiresForce()
    {
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromMilliseconds(100),
            totalBudget: TimeSpan.FromSeconds(2));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("悬挂步", _ => NeverCompletesAsync()),
        ]);

        var outcome = report.Outcomes[0];
        Assert.AreEqual(1, report.Outcomes.Count);
        Assert.AreEqual(ShutdownStepStatus.TimedOut, outcome.Status);
        Assert.IsTrue(report.ForceRequired);
    }

    [TestMethod]
    public async Task RunAsync_WhenStepHangs_StillRunsLaterSteps()
    {
        var laterStepRan = false;
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromMilliseconds(100),
            totalBudget: TimeSpan.FromSeconds(2));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("悬挂步", _ => NeverCompletesAsync()),
            new ShutdownStep("后续步", _ =>
            {
                laterStepRan = true;
                return Task.CompletedTask;
            }),
        ]);

        CollectionAssert.AreEqual(
            new[] { ShutdownStepStatus.TimedOut, ShutdownStepStatus.Completed },
            report.Outcomes.Select(outcome => outcome.Status).ToList());
        Assert.IsTrue(laterStepRan, "悬挂步必须被放弃，后续步必须照常执行。");
    }

    [TestMethod]
    public async Task RunAsync_WhenTotalBudgetIsAlreadyExhausted_SkipsEveryStep()
    {
        // 完全不依赖时钟：totalBudget = Zero ⇒ 第一步就命中 remaining <= Zero 分支。
        var stepBodyRan = false;
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromSeconds(2),
            totalBudget: TimeSpan.Zero);

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("步一", _ =>
            {
                stepBodyRan = true;
                return Task.CompletedTask;
            }),
            new ShutdownStep("步二", _ => Task.CompletedTask),
        ]);

        Assert.AreEqual(2, report.Outcomes.Count);
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Status == ShutdownStepStatus.Skipped));
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Detail == "总时限耗尽"));
        Assert.IsFalse(stepBodyRan, "总时限已耗尽时不得调用步骤体。");
        Assert.IsTrue(report.ForceRequired);
    }

    [TestMethod]
    public async Task RunAsync_WhenTotalBudgetRunsOut_StopsStartingNewSteps()
    {
        // 位置无关断言：只要求「至少有一步未被启动」，不断言是第几步——
        // 边界落在哪一步取决于计时器粒度，断言位置必然 flaky（§3.3）。
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromMilliseconds(50),
            totalBudget: TimeSpan.FromMilliseconds(120));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("悬挂步一", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步二", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步三", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步四", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步五", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步六", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步七", _ => NeverCompletesAsync()),
            new ShutdownStep("悬挂步八", _ => NeverCompletesAsync()),
        ]);

        Assert.AreEqual(8, report.Outcomes.Count);
        Assert.IsTrue(report.ForceRequired);
        Assert.IsTrue(
            report.Outcomes.Any(outcome =>
                outcome.Status == ShutdownStepStatus.Skipped && outcome.Detail == "总时限耗尽"),
            "总时限耗尽后必须至少有一步未被启动。");
    }

    [TestMethod]
    public async Task RunAsync_WhenStepFaults_RecordsFaultAndContinuesWithoutForce()
    {
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromSeconds(2),
            totalBudget: TimeSpan.FromSeconds(5));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("抛错步", _ => throw new InvalidOperationException("boom")),
            new ShutdownStep("后续步", _ => Task.CompletedTask),
        ]);

        CollectionAssert.AreEqual(
            new[] { ShutdownStepStatus.Faulted, ShutdownStepStatus.Completed },
            report.Outcomes.Select(outcome => outcome.Status).ToList());
        StringAssert.Contains(report.Outcomes[0].Detail, "boom");
        Assert.IsFalse(report.ForceRequired, "异常表示该步已结束，不必强制退出。");
    }

    [TestMethod]
    public async Task RunAsync_WhenAlreadyCancelled_SkipsEverythingAndRequiresForce()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromSeconds(2),
            totalBudget: TimeSpan.FromSeconds(5));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("步一", _ => Task.CompletedTask),
            new ShutdownStep("步二", _ => Task.CompletedTask),
        ],
            cancelled.Token);

        Assert.AreEqual(2, report.Outcomes.Count);
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Status == ShutdownStepStatus.Skipped));
        Assert.IsTrue(report.Outcomes.All(outcome => outcome.Detail == "已取消"));
        Assert.IsTrue(report.ForceRequired);
    }

    [TestMethod]
    public async Task RunAsync_PassesTokenThatCancelsAtStepBudget()
    {
        var observedCancellation = false;
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromMilliseconds(100),
            totalBudget: TimeSpan.FromSeconds(2));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("监听取消", async ct =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    observedCancellation = true;
                    throw;
                }
            }),
        ]);

        var outcome = report.Outcomes[0];
        Assert.AreEqual(1, report.Outcomes.Count);
        Assert.AreEqual(ShutdownStepStatus.TimedOut, outcome.Status);
        await WaitUntilAsync(() => observedCancellation);
    }

    [TestMethod]
    public async Task RunAsync_WhenGateAcquisitionTimesOut_DoesNotReleaseTheGate()
    {
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var acquired = false;
        var sequencer = new ShutdownSequencer(
            perStepBudget: TimeSpan.FromMilliseconds(100),
            totalBudget: TimeSpan.FromSeconds(2));

        var report = await sequencer.RunAsync(
        [
            new ShutdownStep("抢 gate", async ct =>
            {
                await gate.WaitAsync(ct);
                acquired = true;
                gate.Release();
            }),
        ]);

        Assert.AreEqual(1, report.Outcomes.Count);
        Assert.AreEqual(ShutdownStepStatus.TimedOut, report.Outcomes[0].Status);
        Assert.IsFalse(acquired, "gate 仍被测试持有，步骤不可能获取成功。");
        Assert.AreEqual(0, gate.CurrentCount, "获取超时时不得释放 gate，否则会过度释放。");
        // 故意不 Release：被放弃的等待者仍可能在队列里，释放会把计数交给它，
        // 那是正常行为，但会让断言变成竞态。测试到此结束，gate 随测试一起丢弃。
    }

    [TestMethod]
    public void Report_ListsUnfinishedStepNamesInOrder()
    {
        var report = new ShutdownReport(
        [
            new ShutdownStepOutcome("提醒扫描收尾", ShutdownStepStatus.Completed),
            new ShutdownStepOutcome("每日备份收尾", ShutdownStepStatus.TimedOut, "超出本步预算"),
            new ShutdownStepOutcome("结算写入收尾", ShutdownStepStatus.Faulted, "boom"),
            new ShutdownStepOutcome("手机同步停止", ShutdownStepStatus.Skipped, "已取消"),
        ]);

        CollectionAssert.AreEqual(
            new[] { "每日备份收尾", "结算写入收尾", "手机同步停止" },
            report.Unfinished.Select(outcome => outcome.Name).ToList());
        StringAssert.Contains(report.Summary, "每日备份收尾");
        StringAssert.Contains(report.Summary, "超时");
    }

    private static Task NeverCompletesAsync()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return never.Task;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.IsTrue(condition(), "等待条件超时。");
    }
}
