namespace SiteWindows.Core.Models;

/// <summary>
/// 新建事项的可写字段。派生时间戳、owner、pending_decision 与系统字段不在写契约中。
/// </summary>
public sealed record ItemDraft
{
    /// <summary>Optional explicit canonical type; ItemType remains the legacy UI projection.</summary>
    public string CanonicalType { get; init; } = "";
    public string ItemType { get; init; } = "";
    public string Text { get; init; } = "";
    public string Photos { get; init; } = "[]";
    public string SiteArea { get; init; } = "";
    public string LinkedNode { get; init; } = "";
    public string Tags { get; init; } = "[]";
    public string Status { get; init; } = "";
    public string DueAt { get; init; } = "";
    public string RemindAt { get; init; } = "";
    public string Priority { get; init; } = "";
    public string Assigner { get; init; } = "";
    public string NextAction { get; init; } = "";
    public int? NeedsReport { get; init; }
    public string Result { get; init; } = "";
    public string Category { get; init; } = "";
    public string Severity { get; init; } = "";
    public string RectifyPhotos { get; init; } = "[]";
    public string BizType { get; init; } = "";
    public string SourceKind { get; init; } = "";
    public string PlannedDate { get; init; } = "";
    public string OriginRef { get; init; } = "";
    public string CanonicalStatus { get; init; } = "";
    public string BusinessDate { get; init; } = "";
}

/// <summary>
/// PATCH 原始字段集。实现严格按 04 §四白名单解释键名；未知键、owner、pending_decision 与派生戳均拒绝。
/// </summary>
public sealed record ItemPatch(IReadOnlyDictionary<string, object?> Fields);

/// <summary>闭环模式：正常闭环必须完成全部下一步；终止闭环可保留未完成条目。</summary>
public enum CloseMode
{
    Normal,
    Terminate,
}

/// <summary>追加卷宗时间线的受限请求。动作仅可为 append_text、append_photo 或 note。</summary>
public sealed record TimelineAppendRequest(string Action, string Content);

/// <summary>随手记升格为 task 时允许补充的任务字段；原文与发现照片始终由源 note 承接。</summary>
public sealed record PromotionDraft
{
    public string DueAt { get; init; } = "";
    public string RemindAt { get; init; } = "";
    public string Priority { get; init; } = "";
    public string Assigner { get; init; } = "";
    public string NextAction { get; init; } = "";
    public int? NeedsReport { get; init; }
    public string BizType { get; init; } = "";
    public string SourceKind { get; init; } = "";
    public string PlannedDate { get; init; } = "";
}

/// <summary>升格事务完成后的源 note 与新建 task。</summary>
public sealed record PromotionResult(SiteItem SourceNote, SiteItem Task);
