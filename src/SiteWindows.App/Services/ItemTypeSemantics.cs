using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// The App-facing read semantics for the shared mobile record model.
/// Canonical fields win whenever present; legacy item_type/status remain a read and input
/// compatibility projection for 1.0 rows and command-line presets.  Keeping this in one place
/// prevents individual WPF view-models from independently collapsing notes and issues.
/// <para>
/// CR-099（设计\98，契约 v2，2026-08-17）：事项定版为**三类** 问题 / 待办 / 记录、状态定版为
/// **三值** 未处理 / 跟进中 / 已闭环，此后不再增减。DAILY_REMINDER / SITE_FACT / IN_PROGRESS /
/// WAITING / CANCELLED 只作为读入口的兼容别名归一，永不写出。
/// </para>
/// </summary>
public static class ItemTypeSemantics
{
    public const string SiteIssue = "SITE_ISSUE";
    public const string WorkTask = "WORK_TASK";
    public const string WorkNote = "WORK_NOTE";

    public const string Open = "OPEN";
    public const string FollowUp = "FOLLOW_UP";
    public const string Done = "DONE";

    public static IReadOnlyList<ItemTypeChoice> TypeChoices { get; } =
    [
        new(SiteIssue, "问题"),
        new(WorkTask, "待办"),
        new(WorkNote, "记录"),
    ];

    /// <summary>契约 v2 `issue_categories`：问题必填、只能四选一。全 App 唯一词表，别处不得再写死。</summary>
    public static IReadOnlyList<string> IssueCategories { get; } = ["安全", "质量", "进度", "协调"];

    /// <summary>
    /// States offered by an ordinary status selector. DONE intentionally remains on the explicit
    /// Close/Terminate paths so checklist/result rules cannot be bypassed by UI binding.
    /// CR-099（设计\98 §一）：状态定版三值后，这两项**就是全部非终态**——不再是"六选二"的裁剪，
    /// 也不再存在"同步收到词表外的值"这种情况（IN_PROGRESS/WAITING 由 <see cref="NormalizeStatus"/> 归一到跟进中）。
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

    /// <summary>Maps canonical values, compat aliases and historical issue/task/note input aliases to the three shared types.</summary>
    public static string NormalizeType(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            SiteIssue or WorkTask or WorkNote => normalized,
            // 契约 v2 compat_type_aliases：只在读入口归一，永不写出。
            "DAILY_REMINDER" => WorkTask,
            "SITE_FACT" => WorkNote,
            "ISSUE" => SiteIssue,
            "TASK" or "WORK_ITEM" => WorkTask,
            "NOTE" => WorkNote,
            _ => normalized,
        };
    }

    /// <summary>Maps canonical status values, Chinese legacy projections and retired aliases to the three lifecycle values.</summary>
    public static string NormalizeStatus(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            Open or "未处理" => Open,
            FollowUp or "跟进中" or "仍需跟踪" => FollowUp,
            Done or "已闭环" => Done,
            // 契约 v2 compat_status_aliases：只在读入口归一，永不写出。
            "IN_PROGRESS" or "进行中" or "WAITING" or "等待中" => FollowUp,
            "CANCELLED" or "已取消" => Done,
            "" => Open,
            _ => normalized,
        };
    }

    /// <summary>Safe legacy projection used for old peers and command-line compatibility.</summary>
    public static string LegacyTypeProjection(string? canonicalType) => NormalizeType(canonicalType) switch
    {
        SiteIssue => "issue",
        WorkTask => "task",
        WorkNote => "note",
        _ => "",
    };

    /// <summary>Legacy Chinese status projection for pre-canonical item rows.</summary>
    public static string LegacyStatusProjection(string? canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        Open => "未处理",
        FollowUp => "跟进中",
        Done => "已闭环",
        _ => "",
    };

    public static string TypeLabel(SiteItem item) => TypeLabel(EffectiveCanonicalType(item));

    public static string TypeLabel(string? canonicalType) => NormalizeType(canonicalType) switch
    {
        SiteIssue => "问题",
        WorkTask => "待办",
        WorkNote => "记录",
        _ => "记录",
    };

    public static string StatusLabel(SiteItem item) => StatusLabel(EffectiveCanonicalStatus(item));

    public static string StatusLabel(string? canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        Open => "未处理",
        FollowUp => "跟进中",
        Done => "已闭环",
        _ => "",
    };

    public static bool IsSiteIssue(SiteItem item) => IsType(item, SiteIssue);
    public static bool IsWorkTask(SiteItem item) => IsType(item, WorkTask);
    public static bool IsWorkNote(SiteItem item) => IsType(item, WorkNote);

    public static bool IsTodo(SiteItem item) => IsTodo(EffectiveCanonicalType(item));

    public static bool IsTodo(string? canonicalType) => NormalizeType(canonicalType) is
        SiteIssue or WorkTask;

    public static bool CanSchedule(SiteItem item) => IsTodo(item);
    public static bool CanClose(SiteItem item) => IsTodo(item);

    public static bool CanPromote(SiteItem item) =>
        EffectiveCanonicalType(item) is WorkNote &&
        item.Archived == 0 &&
        string.IsNullOrWhiteSpace(item.PromotedTo);

    /// <summary>Windows-only management fields apply only to shared lifecycle records.</summary>
    public static bool SupportsTodoManagement(SiteItem item) => IsTodo(item);

    public static bool IsClosed(SiteItem item) =>
        IsTerminal(EffectiveCanonicalStatus(item)) || !string.IsNullOrWhiteSpace(item.ClosedAt);

    public static bool IsTerminal(string? canonicalStatus) => NormalizeStatus(canonicalStatus) is Done;

    public static bool IsEditableNonTerminalStatus(string? canonicalStatus) =>
        NonTerminalLifecycleChoices.Any(choice =>
            string.Equals(choice.CanonicalStatus, NormalizeStatus(canonicalStatus), StringComparison.Ordinal));

    private static bool IsType(SiteItem item, string type) =>
        string.Equals(EffectiveCanonicalType(item), type, StringComparison.Ordinal);
}

public sealed record ItemTypeChoice(string CanonicalType, string Label);
public sealed record LifecycleStatusChoice(string CanonicalStatus, string Label);
