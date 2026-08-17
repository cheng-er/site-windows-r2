namespace SiteWindows.Core.Internal;

/// <summary>
/// The mobile record taxonomy is the shared source of truth.  Legacy item_type/status columns
/// remain as a projection while the UI worktree is being reconciled; canonical_* is authoritative
/// for storage, filtering and the additive 1.1 protocol fields.
/// <para>
/// CR-099（设计\98，契约 v2，2026-08-17）：事项定版为**三类**——SITE_ISSUE 问题 / WORK_TASK 待办 /
/// WORK_NOTE 记录；状态定版为**三值**——OPEN 未处理 / FOLLOW_UP 跟进中 / DONE 已闭环。此后不再增减。
/// DAILY_REMINDER / SITE_FACT / IN_PROGRESS / WAITING / CANCELLED 只作为**读入口的兼容别名**归一
/// （生产库退役类型各 0 条；老备份、旧 APK 残留由此兜住），绝不写出。
/// </para>
/// <para>
/// 状态能收成三值的前提：legacy <c>status</c> 列本来就只有 未处理/跟进中/已闭环 三值
/// （<c>SqliteItemWriter.ValidateValues</c> 硬校验），六状态只活在 <c>canonical_status</c> 一层，
/// 且三个新值取的正是生产在用的值 —— 收敛后两层 1:1，零行改写、零 wire 变更、不 bump schema。
/// 「终止闭环」不是状态而是**闭环模式**（绕过未完成下一步的硬拦），照旧存在，落库写 DONE。
/// </para>
/// </summary>
internal static class CanonicalItemContract
{
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        "SITE_ISSUE", "WORK_TASK", "WORK_NOTE",
    };

    /// <summary>契约 v2 `issue_categories`：SITE_ISSUE 必填且只能是这四个。</summary>
    public static readonly IReadOnlyList<string> IssueCategories = ["安全", "质量", "进度", "协调"];

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "OPEN", "FOLLOW_UP", "DONE",
    };

    /// <summary>契约 v2 `compat_type_aliases` 的反向索引：某个定版类型吸收了哪些退役写法。</summary>
    private static readonly Dictionary<string, string[]> RetiredTypeAliases = new(StringComparer.Ordinal)
    {
        ["SITE_ISSUE"] = ["ISSUE"],
        ["WORK_TASK"] = ["DAILY_REMINDER", "TASK", "WORK_ITEM"],
        ["WORK_NOTE"] = ["SITE_FACT", "NOTE"],
    };

    /// <summary>契约 v2 `compat_status_aliases` 的反向索引。</summary>
    private static readonly Dictionary<string, string[]> RetiredStatusAliases = new(StringComparer.Ordinal)
    {
        ["OPEN"] = [],
        ["FOLLOW_UP"] = ["IN_PROGRESS", "WAITING"],
        ["DONE"] = ["CANCELLED"],
    };

    /// <summary>
    /// 读查询用：与定版值等价的退役写法。老库/老备份里可能仍有这些字面量，
    /// 按类型/按状态取数时要一并命中，否则老行会凭空消失。
    /// </summary>
    public static IReadOnlyList<string> RetiredTypeAliasesFor(string canonicalType) =>
        RetiredTypeAliases.TryGetValue(NormalizeType(canonicalType), out var aliases) ? aliases : [];

    public static IReadOnlyList<string> RetiredStatusAliasesFor(string canonicalStatus) =>
        RetiredStatusAliases.TryGetValue(NormalizeStatus(canonicalStatus), out var aliases) ? aliases : [];

    public static string NormalizeType(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            "SITE_ISSUE" or "WORK_TASK" or "WORK_NOTE" => normalized,
            // 兼容别名（契约 v2 compat_type_aliases）：只在读入口归一，永不写出。
            "DAILY_REMINDER" => "WORK_TASK",
            "SITE_FACT" => "WORK_NOTE",
            "ISSUE" => "SITE_ISSUE",
            "TASK" or "WORK_ITEM" => "WORK_TASK",
            "NOTE" => "WORK_NOTE",
            _ => throw new ArgumentException("item_type/canonical_type 无效。"),
        };
    }

    public static string LegacyType(string canonicalType) => NormalizeType(canonicalType) switch
    {
        "SITE_ISSUE" => "issue",
        "WORK_TASK" => "task",
        "WORK_NOTE" => "note",
        _ => throw new ArgumentOutOfRangeException(nameof(canonicalType)),
    };

    public static bool IsClosureType(string canonicalType) => NormalizeType(canonicalType) is
        "SITE_ISSUE" or "WORK_TASK";

    public static string NormalizeStatus(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            "OPEN" or "未处理" => "OPEN",
            "FOLLOW_UP" or "跟进中" => "FOLLOW_UP",
            "DONE" or "已闭环" => "DONE",
            // 兼容别名（契约 v2 compat_status_aliases）：只在读入口归一，永不写出。
            "IN_PROGRESS" or "WAITING" => "FOLLOW_UP",
            "CANCELLED" => "DONE",
            _ => throw new ArgumentException("status/canonical_status 无效。"),
        };
    }

    public static string LegacyStatus(string canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        "OPEN" => "未处理",
        "FOLLOW_UP" => "跟进中",
        "DONE" => "已闭环",
        _ => throw new ArgumentOutOfRangeException(nameof(canonicalStatus)),
    };

    public static bool IsTerminal(string canonicalStatus) => NormalizeStatus(canonicalStatus) is "DONE";

    public static string TypeForLegacyRow(string legacyType) => NormalizeType(legacyType);

    public static string StatusForLegacyRow(string legacyStatus, string canonicalType)
    {
        if (string.IsNullOrWhiteSpace(legacyStatus))
        {
            return "OPEN";
        }

        return NormalizeStatus(legacyStatus);
    }
}
