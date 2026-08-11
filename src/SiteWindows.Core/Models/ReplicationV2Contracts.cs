namespace SiteWindows.Core.Models;

/// <summary>
/// CR-032：协议 2.0 不可变分段的接收/应用边界。仅 Core 使用；App 与 v1 服务不得调用。
/// </summary>
public interface IReplicationV2MergeService
{
    Task<ReplicationV2ApplyResult> ApplySegmentAsync(
        ReplicationV2ApplyRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ReplicationV2ApplyRequest(
    string ExpectedPeerId,
    string ExpectedEndpointGeneration,
    string ExpectedFileName,
    long PeerFirstRelaySeq,
    ReadOnlyMemory<byte> SegmentUtf8,
    DateTimeOffset AppliedAt);

public sealed record ReplicationV2ApplyResult(
    string PeerId,
    string EndpointGeneration,
    long PreviousCursor,
    long Cursor,
    bool Skipped,
    int InsertedOperationCount,
    int DuplicateOperationCount,
    int AppliedRegisterCount,
    int TimelineAddedCount,
    int RetainedStaleCount,
    int BlockedByDeleteCount,
    IReadOnlyList<ReplicationV2ConflictCandidate> Conflicts);

public sealed record ReplicationV2ConflictCandidate(
    string Table,
    string ItemId,
    string Field,
    string OpAId,
    string OpBId,
    string WinnerOpId,
    string LoserOpId,
    string WinnerValueJson,
    string LoserValueJson,
    string Reason);

public enum ReplicationV2ApplyErrorCode
{
    MalformedSegment,
    UnsupportedProtocol,
    PeerIdentityMismatch,
    GenerationMismatch,
    SegmentIdentityMismatch,
    CursorGap,
    CursorOverlap,
    CursorStateCorruption,
    ResetRequired,
    HashMismatch,
    LimitExceeded,
    IncompleteBatch,
    UnsupportedOperation,
    OperationIdentityConflict,
    CounterExhausted,
    DomainInvariantViolation
}

public sealed class ReplicationV2ApplyException : Exception
{
    public ReplicationV2ApplyException(
        ReplicationV2ApplyErrorCode code,
        string message,
        bool resetRequired = false,
        long? expectedRelaySeq = null)
        : base(message)
    {
        Code = code;
        ResetRequired = resetRequired;
        ExpectedRelaySeq = expectedRelaySeq;
    }

    public ReplicationV2ApplyErrorCode Code { get; }

    public bool ResetRequired { get; }

    public long? ExpectedRelaySeq { get; }
}
