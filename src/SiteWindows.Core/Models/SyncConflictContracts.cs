namespace SiteWindows.Core.Models;

/// <summary>CR-033：冲突解决的四种动作。</summary>
public enum SyncConflictResolutionKind
{
    KeepWinner,
    ReapplyLoser,
    Custom,
    Dismiss,
}

/// <summary>CR-033：一条冲突记录的公共映射（与 sync_conflicts 20 列同序）。</summary>
public sealed record SyncConflictRecord(
    string ConflictId,
    string Table,
    string ItemId,
    string Field,
    string DetectedAt,
    string OpAId,
    string OpAValueJson,
    long OpALogicalVersion,
    string OpAOriginDeviceId,
    string OpBId,
    string OpBValueJson,
    long OpBLogicalVersion,
    string OpBOriginDeviceId,
    string WinnerOpId,
    string LoserOpId,
    string Status,
    string Resolution,
    string ResolutionOpId,
    string ResolutionNote,
    string ResolvedAt);

/// <summary>CR-033：冲突解决请求。Custom 时 CustomValueJson 必须是恰好一个合法 JSON 值。</summary>
public sealed record SyncConflictResolutionRequest(
    string ConflictId,
    SyncConflictResolutionKind Kind,
    string CustomValueJson,
    string ResolutionNote,
    DateTimeOffset ResolvedAt);

/// <summary>CR-033：冲突解决结果。resolution_op_id 在 reapply_loser/custom 时为新本地 op 的 32-hex ID。</summary>
public sealed record SyncConflictResolutionResult(
    string ConflictId,
    string Status,
    string Resolution,
    string ResolutionOperationId);
