using System.Diagnostics;

namespace SiteWindows.App.Services;

/// <summary>
/// CR-022：一个具名关停步骤。传入的 ct 在该步预算耗尽时取消，步骤应尽快协作退出。
/// </summary>
public sealed record ShutdownStep(string Name, Func<CancellationToken, Task> RunAsync);

/// <summary>CR-022：单个关停步骤的结局。</summary>
public enum ShutdownStepStatus
{
    Completed,
    TimedOut,
    Faulted,
    Skipped,
}

public sealed record ShutdownStepOutcome(string Name, ShutdownStepStatus Status, string Detail = "");

/// <summary>CR-022：关停报告。ForceRequired 为真表示有步骤没收尾，调用方必须走强制退出。</summary>
public sealed record ShutdownReport(IReadOnlyList<ShutdownStepOutcome> Outcomes)
{
    /// <summary>只有「超时」和「未执行」要求强制；「异常」表示该步已结束（虽然失败），不必强制。</summary>
    public bool ForceRequired =>
        Outcomes.Any(outcome =>
            outcome.Status is ShutdownStepStatus.TimedOut or ShutdownStepStatus.Skipped);

    public IReadOnlyList<ShutdownStepOutcome> Unfinished =>
        Outcomes.Where(outcome => outcome.Status is not ShutdownStepStatus.Completed).ToList();

    public string Summary =>
        Outcomes.Count == 0
            ? "无关停步骤"
            : string.Join("；", Outcomes.Select(outcome =>
                $"{outcome.Name}={Label(outcome.Status)}"
                + (string.IsNullOrEmpty(outcome.Detail) ? "" : $"（{outcome.Detail}）")));

    private static string Label(ShutdownStepStatus status) => status switch
    {
        ShutdownStepStatus.Completed => "完成",
        ShutdownStepStatus.TimedOut => "超时",
        ShutdownStepStatus.Faulted => "异常",
        _ => "未执行",
    };
}

/// <summary>
/// CR-022：按序执行具名关停步骤。每步限时，总时限兜底；某步超时即放弃它并继续下一步。
/// <para>
/// **本类绝不终止进程**：它只返回报告，由调用方决定是否强制退出。
/// 若在此处调用 Environment.Exit，单元测试会把测试宿主一起杀掉。
/// </para>
/// </summary>
public sealed class ShutdownSequencer(TimeSpan perStepBudget, TimeSpan totalBudget)
{
    /// <summary>
    /// 【§3.4 修订，必须有】低于这个额度就不再启动新步骤，直接判「未执行」。
    /// 原因：亚毫秒的 Task.Delay 根本不等（实测 0.2ms→0.005ms、0.9ms→0.000ms），
    /// 于是残余预算一旦落到亚毫秒，就会「启动步骤体→微秒后抛弃」——
    /// 对真实步骤等于去开一个 gate 等待或 DisposeAsync 再立刻丢掉，
    /// 而且 Stopwatch 几乎不前进，残余永远到不了零，后续步骤全被误报成「超时」。
    /// </summary>
    private static readonly TimeSpan MinimumStepBudget = TimeSpan.FromMilliseconds(1);

    public async Task<ShutdownReport> RunAsync(
        IReadOnlyList<ShutdownStep> steps,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<ShutdownStepOutcome>(steps.Count);
        var clock = Stopwatch.StartNew();

        foreach (var step in steps)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                outcomes.Add(new ShutdownStepOutcome(step.Name, ShutdownStepStatus.Skipped, "已取消"));
                continue;
            }

            var remaining = totalBudget - clock.Elapsed;
            if (remaining < MinimumStepBudget)   // 【§3.4 修订】原为 <= TimeSpan.Zero
            {
                outcomes.Add(new ShutdownStepOutcome(step.Name, ShutdownStepStatus.Skipped, "总时限耗尽"));
                continue;
            }

            var budget = perStepBudget < remaining ? perStepBudget : remaining;
            outcomes.Add(await RunStepAsync(step, budget, cancellationToken));
        }

        return new ShutdownReport(outcomes);
    }

    private static async Task<ShutdownStepOutcome> RunStepAsync(
        ShutdownStep step,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        // 两个计时器各有分工，都不能删：
        //   budgetSource —— 协作信号，让肯听 token 的步骤自己尽快退出；
        //   Task.Delay   —— 兜底上限，防住那些压根不理 token 的底层 I/O。
        using var budgetSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetSource.CancelAfter(budget);

        Task work;
        try
        {
            work = step.RunAsync(budgetSource.Token);
        }
        catch (Exception exception)
        {
            return new ShutdownStepOutcome(step.Name, ShutdownStepStatus.Faulted, exception.Message);
        }

        using var delaySource = new CancellationTokenSource();
        var finished = await Task.WhenAny(work, Task.Delay(budget, delaySource.Token));
        delaySource.Cancel();

        if (!ReferenceEquals(finished, work))
        {
            // 【§3.2 修订，必须有】显式取消，不能只靠 CancelAfter：
            // 本方法返回时 using 会 Dispose budgetSource，而 Dispose 会把
            // 尚未触发的 CancelAfter 定时器一并取消——于是被放弃的步骤
            // 永远收不到取消信号（设计方实测：仅 22.5% 收到；加这行后 100%）。
            budgetSource.Cancel();
            Observe(work);
            return new ShutdownStepOutcome(step.Name, ShutdownStepStatus.TimedOut, "超出本步预算");
        }

        if (work.IsCanceled || (work.IsFaulted && IsCancellation(work.Exception)))
        {
            return new ShutdownStepOutcome(step.Name, ShutdownStepStatus.TimedOut, "步骤响应取消后退出");
        }

        if (work.IsFaulted)
        {
            return new ShutdownStepOutcome(
                step.Name,
                ShutdownStepStatus.Faulted,
                work.Exception?.InnerException?.Message ?? "未知异常");
        }

        return new ShutdownStepOutcome(step.Name, ShutdownStepStatus.Completed);
    }

    /// <summary>被放弃的步骤仍要观察其异常，避免日后以 UnobservedTaskException 形式炸出来。</summary>
    private static void Observe(Task work) =>
        _ = work.ContinueWith(
            static abandoned => _ = abandoned.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static bool IsCancellation(AggregateException? exception) =>
        exception is not null
        && exception.InnerExceptions.All(inner => inner is OperationCanceledException);
}
