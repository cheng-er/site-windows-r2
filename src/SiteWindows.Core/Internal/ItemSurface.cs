using System.Globalization;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// R2：items 列的单一事实来源 —— 全列有序表 / 冻结复制字段集 / 行读取 / 值字典。
/// 未来加列只改这里；ItemSurfaceAgreementTests 保证各消费路径永不漂移。
    /// 全列顺序即所有 SELECT / INSERT 的列序；复制面 = 全列减去
/// id / updated_at / due_updated_at / remind_updated_at / sync_rev 五个派生或本地字段。
/// </summary>
internal static class ItemSurface
{
    public static IReadOnlyList<string> AllColumns { get; } =
    [
        "id", "item_type", "text", "photos", "created_at", "created_by", "site_area",
        "linked_node", "tags", "updated_at", "status", "due_at", "due_updated_at",
        "remind_at", "remind_updated_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity",
        "rectify_photos", "biz_type", "source_kind", "planned_date", "archived", "promoted_to",
        "promoted_from", "pending_decision", "origin_ref", "sync_rev",
        "canonical_type", "canonical_status", "business_date", "created_at_ms", "updated_at_ms", "status_updated_at_ms",
        "due_updated_at_ms", "remind_updated_at_ms", "closed_at_ms",
        // CR-100：「不补全」是电脑端待补全队列的本地状态，手机端无此概念，故不进复制面。
        "completion_ignored",
    ];

    private static readonly string[] ReplicatedFieldList =
    [
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref", "canonical_type", "canonical_status", "business_date",
        "created_at_ms", "updated_at_ms", "status_updated_at_ms", "due_updated_at_ms", "remind_updated_at_ms", "closed_at_ms",
    ];

    /// <summary>CR-031 设计 31 §5.1 的 items 冻结复制面（不含派生/本地字段）。</summary>
    public static IReadOnlySet<string> ReplicatedFields { get; } =
        new HashSet<string>(ReplicatedFieldList, StringComparer.Ordinal);

    /// <summary>「SELECT … FROM items」的列段（按 AllColumns 顺序）。</summary>
    public static string SelectClause => string.Join(", ", AllColumns);

    public static SiteItem ReadSiteItem(SqliteDataReader reader) => new()
    {
        Id = GetString(reader, 0),
        ItemType = GetString(reader, 1),
        Text = GetString(reader, 2),
        Photos = GetString(reader, 3),
        CreatedAt = GetString(reader, 4),
        CreatedBy = GetString(reader, 5),
        SiteArea = GetString(reader, 6),
        LinkedNode = GetString(reader, 7),
        Tags = GetString(reader, 8),
        UpdatedAt = GetString(reader, 9),
        Status = GetString(reader, 10),
        DueAt = GetString(reader, 11),
        DueUpdatedAt = GetString(reader, 12),
        RemindAt = GetString(reader, 13),
        RemindUpdatedAt = GetString(reader, 14),
        Priority = GetString(reader, 15),
        Owner = GetString(reader, 16),
        Assigner = GetString(reader, 17),
        NextAction = GetString(reader, 18),
        NextSteps = GetString(reader, 19),
        NeedsReport = GetInt32(reader, 20),
        Result = GetString(reader, 21),
        ClosedAt = GetString(reader, 22),
        ClosedBy = GetString(reader, 23),
        Category = GetString(reader, 24),
        Severity = GetString(reader, 25),
        RectifyPhotos = GetString(reader, 26),
        BizType = GetString(reader, 27),
        SourceKind = GetString(reader, 28),
        PlannedDate = GetString(reader, 29),
        Archived = GetInt32(reader, 30),
        PromotedTo = GetString(reader, 31),
        PromotedFrom = GetString(reader, 32),
        PendingDecision = GetInt32(reader, 33),
        OriginRef = GetString(reader, 34),
        SyncRev = GetInt32(reader, 35),
        CanonicalType = GetString(reader, 36),
        CanonicalStatus = GetString(reader, 37),
        BusinessDate = GetString(reader, 38),
        CreatedAtMillis = GetInt64(reader, 39),
        UpdatedAtMillis = GetInt64(reader, 40),
        StatusUpdatedAtMillis = GetInt64(reader, 41),
        DueUpdatedAtMillis = GetInt64(reader, 42),
        RemindUpdatedAtMillis = GetInt64(reader, 43),
        ClosedAtMillis = GetInt64(reader, 44),
        CompletionIgnored = GetInt32(reader, 45),
    };

    public static Dictionary<string, object> ToValues(SiteItem item) => new(StringComparer.Ordinal)
    {
        ["id"] = item.Id,
        ["item_type"] = item.ItemType,
        ["text"] = item.Text,
        ["photos"] = item.Photos,
        ["created_at"] = item.CreatedAt,
        ["created_by"] = item.CreatedBy,
        ["site_area"] = item.SiteArea,
        ["linked_node"] = item.LinkedNode,
        ["tags"] = item.Tags,
        ["updated_at"] = item.UpdatedAt,
        ["status"] = item.Status,
        ["due_at"] = item.DueAt,
        ["due_updated_at"] = item.DueUpdatedAt,
        ["remind_at"] = item.RemindAt,
        ["remind_updated_at"] = item.RemindUpdatedAt,
        ["priority"] = item.Priority,
        ["owner"] = item.Owner,
        ["assigner"] = item.Assigner,
        ["next_action"] = item.NextAction,
        ["next_steps"] = item.NextSteps,
        ["needs_report"] = item.NeedsReport,
        ["result"] = item.Result,
        ["closed_at"] = item.ClosedAt,
        ["closed_by"] = item.ClosedBy,
        ["category"] = item.Category,
        ["severity"] = item.Severity,
        ["rectify_photos"] = item.RectifyPhotos,
        ["biz_type"] = item.BizType,
        ["source_kind"] = item.SourceKind,
        ["planned_date"] = item.PlannedDate,
        ["archived"] = item.Archived,
        ["promoted_to"] = item.PromotedTo,
        ["promoted_from"] = item.PromotedFrom,
        ["pending_decision"] = item.PendingDecision,
        ["origin_ref"] = item.OriginRef,
        ["sync_rev"] = item.SyncRev,
        ["canonical_type"] = item.CanonicalType,
        ["canonical_status"] = item.CanonicalStatus,
        ["business_date"] = item.BusinessDate,
        ["created_at_ms"] = item.CreatedAtMillis,
        ["updated_at_ms"] = item.UpdatedAtMillis,
        ["status_updated_at_ms"] = item.StatusUpdatedAtMillis,
        ["due_updated_at_ms"] = item.DueUpdatedAtMillis,
        ["remind_updated_at_ms"] = item.RemindUpdatedAtMillis,
        ["closed_at_ms"] = item.ClosedAtMillis,
        ["completion_ignored"] = item.CompletionIgnored,
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private static int GetInt32(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetInt64(ordinal), CultureInfo.InvariantCulture);

    private static long GetInt64(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0L : reader.GetInt64(ordinal);
}
