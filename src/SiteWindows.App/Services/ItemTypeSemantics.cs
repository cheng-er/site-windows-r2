using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// The App-facing read semantics for the shared mobile record model.
/// Canonical fields win whenever present; legacy item_type/status remain a read and input
/// compatibility projection for 1.0 rows and command-line presets.  Keeping this in one place
/// prevents individual WPF view-models from independently collapsing facts, notes and reminders.
/// </summary>
public static class ItemTypeSemantics
{
    public const string DailyReminder = "DAILY_REMINDER";
    public const string SiteFact = "SITE_FACT";
    public const string SiteIssue = "SITE_ISSUE";
    public const string WorkTask = "WORK_TASK";
    public const string WorkNote = "WORK_NOTE";

    public const string Open = "OPEN";
    public const string FollowUp = "FOLLOW_UP";
    public const string InProgress = "IN_PROGRESS";
    public const string Waiting = "WAITING";
    public const string Done = "DONE";
    public const string Cancelled = "CANCELLED";

    public static IReadOnlyList<ItemTypeChoice> TypeChoices { get; } =
    [
        new(DailyReminder, "日常提醒"),
        new(SiteFact, "现场事实"),
        new(SiteIssue, "现场问题"),
        new(WorkTask, "工作任务"),
        new(WorkNote, "工作记录"),
    ];

    /// <summary>
    /// States offered by an ordinary status selector. DONE and CANCELLED intentionally remain
    /// on the explicit Close/Terminate paths so checklist/result rules cannot be bypassed by UI binding.
    /// CR-098（设计\97 §二.4）：收成两项。生产 58 条里 IN_PROGRESS / WAITING 从未出现过；
    /// 词表映射（<see cref="NormalizeStatus"/>）保留全部值，同步收到它们仍能显示——
    /// TodoLive 对"当前值不在选项里"的行会补一项，不会丢。
    /// </summary>
    public static IReadOnlyList<LifecycleStatusChoice> NonTerminalLifecycleChoices { get; } =
    [
        new(Open, "未处理"),
        new(FollowUp, "跟进中"),
    ];

    public static string EffectiveCanonicalType(SiteItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return EffectiveCanonicalType(item.CanonicalType, item.ItemType);
    }

    public static string EffectiveCanonicalType(string? canonicalType, string? legacyItemType = null)
    {
        if (!string.IsNullOrWhiteSpace(canonicalType))
            return NormalizeType(canonicalType);
        return NormalizeType(legacyItemType);
    }

    public static string EffectiveCanonicalStatus(SiteItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return EffectiveCanonicalStatus(item.CanonicalStatus, item.Status);
    }

    public static string EffectiveCanonicalStatus(string? canonicalStatus, string? legacyStatus = null)
    {
        if (!string.IsNullOrWhiteSpace(canonicalStatus))
            return NormalizeStatus(canonicalStatus);
        return NormalizeStatus(legacyStatus);
    }

    /// <summary>Maps canonical values and historical issue/task/note input aliases to the five shared types.</summary>
    public static string NormalizeType(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            DailyReminder or SiteFact or SiteIssue or WorkTask or WorkNote => normalized,
            "ISSUE" => SiteIssue,
            "TASK" or "WORK_ITEM" => WorkTask,
            "NOTE" => WorkNote,
            _ => normalized,
        };
    }

    /// <summary>Maps canonical status values and Chinese legacy projections to six lifecycle values.</summary>
    public static string NormalizeStatus(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            Open or "未处理" => Open,
            FollowUp or "跟进中" or "仍需跟踪" => FollowUp,
            InProgress or "进行中" => InProgress,
            Waiting or "等待中" => Waiting,
            Done or "已闭环" => Done,
            Cancelled or "已取消" => Cancelled,
            "" => Open,
            _ => normalized,
        };
    }

    /// <summary>Safe legacy projection used for old peers and command-line compatibility.</summary>
    public static string LegacyTypeProjection(string? canonicalType) => NormalizeType(canonicalType) switch
    {
        SiteIssue => "issue",
        WorkTask or DailyReminder => "task",
        SiteFact or WorkNote => "note",
        _ => "",
    };

    /// <summary>Legacy Chinese status projection for pre-canonical item rows.</summary>
    public static string LegacyStatusProjection(string? canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        Open => "未处理",
        FollowUp or InProgress or Waiting => "跟进中",
        Done or Cancelled => "已闭环",
        _ => "",
    };

    public static string TypeLabel(SiteItem item) => TypeLabel(EffectiveCanonicalType(item));

    public static string TypeLabel(string? canonicalType) => NormalizeType(canonicalType) switch
    {
        DailyReminder => "日常提醒",
        SiteFact => "现场事实",
        SiteIssue => "现场问题",
        WorkTask => "工作任务",
        WorkNote => "工作记录",
        _ => "记录",
    };

    public static string StatusLabel(SiteItem item) => StatusLabel(EffectiveCanonicalStatus(item));

    public static string StatusLabel(string? canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        Open => "未处理",
        FollowUp => "跟进中",
        InProgress => "进行中",
        Waiting => "等待中",
        Done => "已闭环",
        Cancelled => "已取消",
        _ => "",
    };

    public static bool IsDailyReminder(SiteItem item) => IsType(item, DailyReminder);
    public static bool IsSiteFact(SiteItem item) => IsType(item, SiteFact);
    public static bool IsSiteIssue(SiteItem item) => IsType(item, SiteIssue);
    public static bool IsWorkTask(SiteItem item) => IsType(item, WorkTask);
    public static bool IsWorkNote(SiteItem item) => IsType(item, WorkNote);

    public static bool IsTodo(SiteItem item) => IsTodo(EffectiveCanonicalType(item));

    public static bool IsTodo(string? canonicalType) => NormalizeType(canonicalType) is
        DailyReminder or SiteIssue or WorkTask;

    public static bool CanSchedule(SiteItem item) => IsTodo(item);
    public static bool CanClose(SiteItem item) => IsTodo(item);

    public static bool CanPromote(SiteItem item) =>
        EffectiveCanonicalType(item) is SiteFact or WorkNote &&
        item.Archived == 0 &&
        string.IsNullOrWhiteSpace(item.PromotedTo);

    /// <summary>Windows-only management fields apply only to shared lifecycle records.</summary>
    public static bool SupportsTodoManagement(SiteItem item) => IsTodo(item);

    public static bool IsClosed(SiteItem item) =>
        IsTerminal(EffectiveCanonicalStatus(item)) || !string.IsNullOrWhiteSpace(item.ClosedAt);

    public static bool IsTerminal(string? canonicalStatus) => NormalizeStatus(canonicalStatus) is Done or Cancelled;

    public static bool IsEditableNonTerminalStatus(string? canonicalStatus) =>
        NonTerminalLifecycleChoices.Any(choice =>
            string.Equals(choice.CanonicalStatus, NormalizeStatus(canonicalStatus), StringComparison.Ordinal));

    private static bool IsType(SiteItem item, string type) =>
        string.Equals(EffectiveCanonicalType(item), type, StringComparison.Ordinal);
}

public sealed record ItemTypeChoice(string CanonicalType, string Label);
public sealed record LifecycleStatusChoice(string CanonicalStatus, string Label);
