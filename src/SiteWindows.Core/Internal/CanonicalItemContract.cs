namespace SiteWindows.Core.Internal;

/// <summary>
/// The mobile record taxonomy is the shared source of truth.  Legacy item_type/status columns
/// remain as a projection while the UI worktree is being reconciled; canonical_* is authoritative
/// for storage, filtering and the additive 1.1 protocol fields.
/// </summary>
internal static class CanonicalItemContract
{
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        "DAILY_REMINDER", "SITE_FACT", "SITE_ISSUE", "WORK_TASK", "WORK_NOTE",
    };

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "OPEN", "FOLLOW_UP", "IN_PROGRESS", "WAITING", "DONE", "CANCELLED",
    };

    public static string NormalizeType(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            "DAILY_REMINDER" or "SITE_FACT" or "SITE_ISSUE" or "WORK_TASK" or "WORK_NOTE" => normalized,
            "ISSUE" => "SITE_ISSUE",
            "TASK" or "WORK_ITEM" => "WORK_TASK",
            "NOTE" => "WORK_NOTE",
            _ => throw new ArgumentException("item_type/canonical_type 无效。"),
        };
    }

    public static string LegacyType(string canonicalType) => NormalizeType(canonicalType) switch
    {
        "SITE_ISSUE" => "issue",
        "WORK_TASK" or "DAILY_REMINDER" => "task",
        "SITE_FACT" or "WORK_NOTE" => "note",
        _ => throw new ArgumentOutOfRangeException(nameof(canonicalType)),
    };

    public static bool IsClosureType(string canonicalType) => NormalizeType(canonicalType) is
        "DAILY_REMINDER" or "SITE_ISSUE" or "WORK_TASK";

    public static string NormalizeStatus(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant();
        return normalized switch
        {
            "OPEN" or "未处理" => "OPEN",
            "FOLLOW_UP" or "跟进中" => "FOLLOW_UP",
            "IN_PROGRESS" => "IN_PROGRESS",
            "WAITING" => "WAITING",
            "DONE" or "已闭环" => "DONE",
            "CANCELLED" => "CANCELLED",
            _ => throw new ArgumentException("status/canonical_status 无效。"),
        };
    }

    public static string LegacyStatus(string canonicalStatus) => NormalizeStatus(canonicalStatus) switch
    {
        "OPEN" => "未处理",
        "FOLLOW_UP" or "IN_PROGRESS" or "WAITING" => "跟进中",
        "DONE" or "CANCELLED" => "已闭环",
        _ => throw new ArgumentOutOfRangeException(nameof(canonicalStatus)),
    };

    public static bool IsTerminal(string canonicalStatus) => NormalizeStatus(canonicalStatus) is "DONE" or "CANCELLED";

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
