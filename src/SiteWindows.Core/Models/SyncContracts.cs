namespace SiteWindows.Core.Models;

/// <summary>
/// A file obtained from the sync transport. The transport never exposes credentials through
/// this contract; callers only receive the requested path and its bytes.
/// </summary>
public sealed record RemoteFile(string Path, byte[] Content, DateTimeOffset? LastModified);

/// <summary>A direct child returned when enumerating a remote folder.</summary>
public sealed record RemoteEntry(string Path, bool IsDirectory, DateTimeOffset? LastModified);

/// <summary>
/// Paths and non-secret operational settings for one synchronization endpoint. Defaults follow
/// the shared site-console protocol and deliberately do not contain connection credentials.
/// </summary>
public sealed record SyncOptions
{
    public string RemoteRoot { get; init; } = "/工地记录";
    public string UplinkPath { get; init; } = "/工地记录/待办/上行.json";
    public string DownlinkPath { get; init; } = "/工地记录/待办/下行.json";
    public string MobileSnapshotPath { get; init; } = "/工地记录/驾驶舱/手机快照.html";
    public string DataDirectory { get; init; } = "";
    public string SiteRecordDirectory { get; init; } = "";
}

/// <summary>A per-record ingest issue. It intentionally contains no transport configuration.</summary>
public sealed record SyncFailure(string Stream, string ItemId, string Reason);

/// <summary>Structured result for one ingest pass.</summary>
public sealed record IngestResult
{
    public int DailyLogsImported { get; init; }
    public int Inserted { get; init; }
    public int Updated { get; init; }
    public int TimelineAppended { get; init; }
    public int AutoClosed { get; init; }
    public int Skipped { get; init; }
    public int FailedItems { get; init; }
    public int Acknowledged { get; init; }
    public bool UplinkPresent { get; init; }
    public bool FileFailed { get; init; }
    public IReadOnlyList<SyncFailure> Failures { get; init; } = Array.Empty<SyncFailure>();
}

/// <summary>Structured result for one export pass.</summary>
public sealed record ExportResult
{
    public int EventsPackaged { get; init; }
    public int PendingEvents { get; init; }
    public int PrunedEvents { get; init; }
    public bool DownlinkPutSucceeded { get; init; }
    public bool MobileSnapshotPutSucceeded { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>Combined result for one full ingest then export cycle.</summary>
public sealed record SyncOnceResult(IngestResult Ingest, ExportResult Export);
