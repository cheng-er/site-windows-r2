namespace SiteWindows.Core.Models;

public sealed record RecurrenceDraft
{
    public bool Enabled { get; init; } = true;
    public string Template { get; init; } = "";
    public string Rule { get; init; } = "";
    public int LeadDays { get; init; }
    public string NextDue { get; init; } = "";
}

public sealed record RecurrenceUpdate
{
    public string Template { get; init; } = "";
    public string Rule { get; init; } = "";
    public int LeadDays { get; init; }
    public string NextDue { get; init; } = "";
}

public sealed record RecurrenceSettlementResult(
    int GeneratedCount,
    int SkippedPeriods,
    int SuppressedReminderCount,
    IReadOnlyList<SiteItem> GeneratedItems);

/// <summary>B1/R3：提醒扫描结果——候选提醒与逐条跳过报告（坏时间戳只跳该条）。</summary>
public sealed record ReminderScanResult(
    IReadOnlyList<ReminderCandidate> Candidates,
    IReadOnlyList<ReminderSkipReport> Skipped);

/// <summary>B1/R3：单条被跳过的提醒报告；Reason 必须为可定位的安全原因，不含原始脏值。</summary>
public sealed record ReminderSkipReport(
    string ItemId,
    ReminderKind Kind,
    string Reason);

/// <summary>B1/R3：设置页诊断四项的 Core 只读快照；schema 原样显示数据库 meta 当前值。</summary>
public sealed record SettingsDiagnosticsSnapshot(
    string SchemaVersion,
    DateTimeOffset? LastSettlementAt);

public sealed record AiSiteDictionaryEntry(string LinkedNode, string SiteArea);

public sealed record AiPrefillSuggestion(
    string Category,
    string SiteArea,
    string LinkedNode,
    string NextAction,
    string DueAt,
    string RemindAt,
    string Source);

public sealed record AiSniffSuggestion(
    string DueAt,
    string RemindAt,
    int? LeadDays,
    string RecurrenceRule,
    bool SuspectedRecurrence,
    string Source);

public sealed record AiReviewSuggestion(string Text, string Source);

public sealed record AiRecurrenceSuggestion(
    string Template,
    string Rule,
    int LeadDays,
    string Reason,
    string Source);

public sealed record RecentTaskSummary(string Text, string DueAt, string Status);

public sealed record DailyTextInput(string Id, string Text);

public sealed record ObligationSuggestion(
    string TextId,
    string Text,
    string Keyword,
    string Label,
    string Source);

public enum AiErrorKind
{
    Timeout,
    HttpStatus,
    Connection,
    InvalidResponse,
    InvalidConfiguration,
}

public sealed class AiClientException : Exception
{
    public AiClientException(AiErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    public AiErrorKind Kind { get; }
}
