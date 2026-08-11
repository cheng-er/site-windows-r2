using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>CR-023：单条提醒的处置结局。</summary>
public enum ReminderItemStatus
{
    /// <summary>已弹窗且已记入台账。</summary>
    Shown,

    /// <summary>弹窗失败——**未**记账，下一轮会重试。</summary>
    ShowFailed,

    /// <summary>弹窗成功但记账失败——用户已看到，下一轮会重复弹一次。</summary>
    MarkFailed,

    /// <summary>取消，未处理。</summary>
    Skipped,
}

public sealed record ReminderItemOutcome(
    string ItemId,
    ReminderKind Kind,
    ReminderItemStatus Status,
    string Detail = "");

public sealed record ReminderDispatchReport(IReadOnlyList<ReminderItemOutcome> Outcomes)
{
    public int ShownCount => Outcomes.Count(o => o.Status == ReminderItemStatus.Shown);

    public IReadOnlyList<ReminderItemOutcome> Failures =>
        Outcomes.Where(o => o.Status is ReminderItemStatus.ShowFailed or ReminderItemStatus.MarkFailed).ToList();

    public bool HasFailures => Failures.Count > 0;

    public string Summary =>
        Outcomes.Count == 0
            ? "本轮无待发提醒"
            : $"共 {Outcomes.Count} 条，成功 {ShownCount} 条"
              + (HasFailures
                  ? "；失败 " + string.Join("、", Failures.Select(f => $"{f.ItemId}({Label(f.Status)}:{f.Detail})"))
                  : "");

    private static string Label(ReminderItemStatus status) => status switch
    {
        ReminderItemStatus.Shown => "成功",
        ReminderItemStatus.ShowFailed => "弹窗失败",
        ReminderItemStatus.MarkFailed => "记账失败",
        _ => "未处理",
    };
}

/// <summary>
/// CR-023：逐条派发提醒，**一条失败不影响其余**（D5）。
/// 弹窗与记账分别成败：弹窗失败就不记账（下一轮重试才对）；
/// 弹窗成功而记账失败要单独报出来，因为它会让用户下一轮重复收到同一条。
/// </summary>
public sealed class ReminderDispatcher(
    Action<ReminderCandidate> show,
    Func<ReminderCandidate, CancellationToken, Task> markFired)
{
    public async Task<ReminderDispatchReport> DispatchAsync(
        IReadOnlyList<ReminderCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<ReminderItemOutcome>(candidates.Count);

        foreach (var candidate in candidates)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                outcomes.Add(new ReminderItemOutcome(
                    candidate.ItemId, candidate.Kind, ReminderItemStatus.Skipped, "已取消"));
                continue;
            }

            try
            {
                show(candidate);
            }
            catch (Exception exception)
            {
                // 没弹出去就不能记账，否则这条提醒会被永久吞掉。
                outcomes.Add(new ReminderItemOutcome(
                    candidate.ItemId, candidate.Kind, ReminderItemStatus.ShowFailed, exception.Message));
                continue;
            }

            try
            {
                await markFired(candidate, cancellationToken);
            }
            catch (Exception exception)
            {
                outcomes.Add(new ReminderItemOutcome(
                    candidate.ItemId, candidate.Kind, ReminderItemStatus.MarkFailed, exception.Message));
                continue;
            }

            outcomes.Add(new ReminderItemOutcome(candidate.ItemId, candidate.Kind, ReminderItemStatus.Shown));
        }

        return new ReminderDispatchReport(outcomes);
    }
}
