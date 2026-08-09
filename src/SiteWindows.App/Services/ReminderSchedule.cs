namespace SiteWindows.App.Services;

public sealed record ReminderDelay(DateTimeOffset At, string Label);

/// <summary>App 内所有“推迟”入口共用的现场墙钟计算。</summary>
public static class ReminderSchedule
{
    public static ReminderDelay Resolve(string kind, DateTimeOffset now) => kind switch
    {
        "hour" => new ReminderDelay(now.AddHours(1), "1 小时后"),
        "tonight" => ResolveTonight(now),
        "tomorrow" => new ReminderDelay(
            new DateTimeOffset(now.Date.AddDays(1), TimeText.SiteOffset).AddHours(8),
            "明早 08:00"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知推迟档位。"),
    };

    private static ReminderDelay ResolveTonight(DateTimeOffset now)
    {
        var target = new DateTimeOffset(now.Date, TimeText.SiteOffset).AddHours(20);
        if (target > now) return new ReminderDelay(target, "今晚 20:00");
        return new ReminderDelay(target.AddDays(1), "明晚 20:00");
    }
}
