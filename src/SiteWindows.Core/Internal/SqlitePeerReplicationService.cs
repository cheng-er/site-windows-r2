using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqlitePeerReplicationService(SqliteConnectionFactory connections) : IPeerReplicationService
{
    private const string ItemSelect = """
        SELECT id, item_type, text, photos, created_at, created_by, site_area, linked_node,
               tags, updated_at, status, due_at, due_updated_at, remind_at, remind_updated_at,
               priority, owner, assigner, next_action, next_steps, needs_report, result, closed_at,
               closed_by, category, severity, rectify_photos, biz_type, source_kind,
               planned_date, archived, promoted_to, promoted_from, pending_decision,
               origin_ref, sync_rev
        FROM items
        """;

    public async Task<string> ExportEndpointStateAsync(string generatedAt, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generatedAt);

        await using var connection = await connections.OpenReadOnlyAsync(ct);

        var items = await ReadItemsAsync(connection, ct);
        var timeline = await ReadTimelineAsync(connection, ct);
        var nextSteps = await ReadNextStepsAsync(connection, ct);
        var recurrences = await ReadRecurrencesAsync(connection, ct);
        var progressNodes = await ReadProgressNodesAsync(connection, ct);
        var dailyLogs = await ReadDailyLogsAsync(connection, ct);
        var tombstones = await ReadTombstonesAsync(connection, ct);
        var syncRevWatermark = await ReadSyncRevWatermarkAsync(connection, ct);
        var deviceId = await ReadMetaAsync(connection, "device_id", ct);

        var state = new PeerEndpointState
        {
            SchemaVersion = "1.0",
            DeviceId = deviceId,
            GeneratedAt = generatedAt,
            SyncRevWatermark = syncRevWatermark,
            Items = items,
            Timeline = timeline,
            NextSteps = nextSteps,
            Recurrences = recurrences,
            ProgressNodes = progressNodes,
            DailyLogs = dailyLogs,
            Tombstones = tombstones,
        };

        return JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
    }

    public Task<PeerStateSummary> ParsePeerStateAsync(string peerJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerJson);

        using var document = JsonDocument.Parse(peerJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("端点文件顶层必须为对象。");
        }

        var deviceId = GetString(root, "device_id");
        var generatedAt = GetString(root, "generated_at");
        return Task.FromResult(new PeerStateSummary
        {
            DeviceId = deviceId,
            GeneratedAt = generatedAt,
            ItemCount = CountArray(root, "items"),
            TimelineCount = CountArray(root, "timeline"),
            NextStepsCount = CountArray(root, "next_steps"),
            RecurrenceCount = CountArray(root, "recurrences"),
            ProgressNodeCount = CountArray(root, "progress_nodes"),
            DailyLogCount = CountArray(root, "daily_logs"),
            TombstoneCount = CountArray(root, "tombstones"),
        });
    }

    private static async Task<IReadOnlyList<SiteItem>> ReadItemsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"{ItemSelect} ORDER BY created_at DESC, id DESC";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<SiteItem>();
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadSiteItem(reader));
        }

        return items;
    }

    private static async Task<IReadOnlyList<TimelineEntry>> ReadTimelineAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, item_id, at, by_end, action, content, event_id
            FROM timeline
            ORDER BY at ASC, id ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var entries = new List<TimelineEntry>();
        while (await reader.ReadAsync(ct))
        {
            entries.Add(new TimelineEntry
            {
                Id = reader.GetInt64(0),
                ItemId = GetString(reader, 1),
                At = GetString(reader, 2),
                ByEnd = GetString(reader, 3),
                Action = GetString(reader, 4),
                Content = GetString(reader, 5),
                EventId = GetString(reader, 6),
            });
        }

        return entries;
    }

    private static async Task<IReadOnlyList<NextStepsSnapshot>> ReadNextStepsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, next_steps
            FROM items
            WHERE next_steps<>'' AND next_steps<>'[]'
            ORDER BY id
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var snapshots = new List<NextStepsSnapshot>();
        while (await reader.ReadAsync(ct))
        {
            snapshots.Add(new NextStepsSnapshot
            {
                ItemId = GetString(reader, 0),
                NextSteps = GetString(reader, 1),
            });
        }

        return snapshots;
    }

    private static async Task<IReadOnlyList<Recurrence>> ReadRecurrencesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, enabled, template, rule, lead_days, next_due, created_at
            FROM recurrences
            ORDER BY created_at ASC, id ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var recurrences = new List<Recurrence>();
        while (await reader.ReadAsync(ct))
        {
            recurrences.Add(new Recurrence
            {
                Id = GetString(reader, 0),
                Enabled = reader.IsDBNull(1) ? 1 : Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture),
                Template = GetString(reader, 2),
                Rule = GetString(reader, 3),
                LeadDays = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetInt64(4), CultureInfo.InvariantCulture),
                NextDue = GetString(reader, 5),
                CreatedAt = GetString(reader, 6),
            });
        }

        return recurrences;
    }

    private static async Task<IReadOnlyList<ProgressNode>> ReadProgressNodesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, sequence, title, level1, unit, workface, hierarchy, is_summary,
                   is_leaf, status, planned_start, target_finish, latest_progress,
                   actual_finish_date, updated_at, delay_reason, impact_assessment,
                   recovery_action, delay_note, needs_report, gantt, source,
                   locked, locked_at, locked_by
            FROM progress_nodes
            ORDER BY sequence ASC, id ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var nodes = new List<ProgressNode>();
        while (await reader.ReadAsync(ct))
        {
            nodes.Add(new ProgressNode
            {
                Id = GetString(reader, 0),
                Sequence = GetString(reader, 1),
                Title = GetString(reader, 2),
                Level1 = GetString(reader, 3),
                Unit = GetString(reader, 4),
                Workface = GetString(reader, 5),
                Hierarchy = GetString(reader, 6),
                IsSummary = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetInt64(7), CultureInfo.InvariantCulture),
                IsLeaf = reader.IsDBNull(8) ? 0 : Convert.ToInt32(reader.GetInt64(8), CultureInfo.InvariantCulture),
                Status = GetString(reader, 9),
                PlannedStart = GetString(reader, 10),
                TargetFinish = GetString(reader, 11),
                LatestProgress = GetString(reader, 12),
                ActualFinishDate = GetString(reader, 13),
                UpdatedAt = GetString(reader, 14),
                DelayReason = GetString(reader, 15),
                ImpactAssessment = GetString(reader, 16),
                RecoveryAction = GetString(reader, 17),
                DelayNote = GetString(reader, 18),
                NeedsReport = reader.IsDBNull(19) ? 0 : Convert.ToInt32(reader.GetInt64(19), CultureInfo.InvariantCulture),
                Gantt = GetString(reader, 20),
                Source = GetString(reader, 21),
                Locked = reader.IsDBNull(22) ? 0 : Convert.ToInt32(reader.GetInt64(22), CultureInfo.InvariantCulture),
                LockedAt = GetString(reader, 23),
                LockedBy = GetString(reader, 24),
            });
        }

        return nodes;
    }

    private static async Task<IReadOnlyList<DailyLog>> ReadDailyLogsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT date, front, sections, src_mtime, imported_at
            FROM daily_logs
            ORDER BY date ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var logs = new List<DailyLog>();
        while (await reader.ReadAsync(ct))
        {
            logs.Add(new DailyLog
            {
                Date = GetString(reader, 0),
                Front = GetString(reader, 1),
                Sections = GetString(reader, 2),
                SourceModifiedTime = reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
                ImportedAt = GetString(reader, 4),
            });
        }

        return logs;
    }

    private static async Task<IReadOnlyList<TombstoneEntry>> ReadTombstonesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, tbl, deleted_at, by_device
            FROM tombstones
            ORDER BY deleted_at ASC, id ASC
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tombstones = new List<TombstoneEntry>();
        while (await reader.ReadAsync(ct))
        {
            tombstones.Add(new TombstoneEntry
            {
                Id = GetString(reader, 0),
                Table = GetString(reader, 1),
                DeletedAt = GetString(reader, 2),
                ByDevice = GetString(reader, 3),
            });
        }

        return tombstones;
    }

    private static async Task<int> ReadSyncRevWatermarkAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MAX(
              COALESCE((SELECT MAX(sync_rev) FROM items), 0),
              COALESCE((SELECT CAST(v AS INTEGER) FROM meta WHERE k='peer_endpoint_rev'), 0))
            """;
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull
            ? 0
            : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string> ReadMetaAsync(
        SqliteConnection connection,
        string key,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static SiteItem ReadSiteItem(SqliteDataReader reader) => new()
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
        NeedsReport = reader.IsDBNull(20) ? 0 : Convert.ToInt32(reader.GetInt64(20), CultureInfo.InvariantCulture),
        Result = GetString(reader, 21),
        ClosedAt = GetString(reader, 22),
        ClosedBy = GetString(reader, 23),
        Category = GetString(reader, 24),
        Severity = GetString(reader, 25),
        RectifyPhotos = GetString(reader, 26),
        BizType = GetString(reader, 27),
        SourceKind = GetString(reader, 28),
        PlannedDate = GetString(reader, 29),
        Archived = reader.IsDBNull(30) ? 0 : Convert.ToInt32(reader.GetInt64(30), CultureInfo.InvariantCulture),
        PromotedTo = GetString(reader, 31),
        PromotedFrom = GetString(reader, 32),
        PendingDecision = reader.IsDBNull(33) ? 0 : Convert.ToInt32(reader.GetInt64(33), CultureInfo.InvariantCulture),
        OriginRef = GetString(reader, 34),
        SyncRev = reader.IsDBNull(35) ? 0 : Convert.ToInt32(reader.GetInt64(35), CultureInfo.InvariantCulture),
    };

    private static string GetString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    private static int CountArray(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        return value.GetArrayLength();
    }

    private static string GetString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return "";
        }

        return value.GetString() ?? "";
    }
}
