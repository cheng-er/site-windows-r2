using System.Globalization;
using System.Text;
using System.Text.Json;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

/// <summary>
/// P2 endpoint run. It uses only the C2C /端点 folder; the phone 03 paths and service are not
/// referenced here. A monotonically increasing endpoint revision prevents per-item sync_rev from
/// missing changes on another row or content table.
/// </summary>
internal sealed class SqlitePeerC2CService(
    SqliteConnectionFactory connections,
    IRemoteStore remoteStore,
    SyncOptions options) : IPeerC2CService
{
    private string EndpointFolder => $"{options.RemoteRoot.TrimEnd('/', '\\')}/端点";

    public async Task<PeerC2CRunResult> SyncOnceAsync(
        string deviceId,
        bool relayPhoneChanges,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (!remoteStore.IsWritable)
        {
            return new PeerC2CRunResult { Error = "远端存储为只读，无法运行多端同步。" };
        }

        var uploadPath = $"{EndpointFolder}/{deviceId}.json";
        var revision = 0;
        try
        {
            revision = await AllocateEndpointRevisionAsync(deviceId, ct);
            await PublishAsync(uploadPath, now, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PeerC2CRunResult
            {
                UploadedPath = uploadPath,
                PublishedRevision = revision,
                Error = $"发布本机端点失败：{exception.Message}",
            };
        }

        IReadOnlyList<RemoteEntry> entries;
        try
        {
            entries = await remoteStore.ListAsync(EndpointFolder, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PeerC2CRunResult
            {
                UploadedPath = uploadPath,
                PublishedRevision = revision,
                Error = $"列取端点目录失败：{exception.Message}",
            };
        }

        var peerResults = new List<PeerC2CPeerResult>();
        foreach (var entry in entries.Where(entry => !entry.IsDirectory))
        {
            var fileName = Path.GetFileName(entry.Path.TrimEnd('/', '\\'));
            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, $"{deviceId}.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var peerId = Path.GetFileNameWithoutExtension(fileName);
            try
            {
                var file = await remoteStore.GetAsync(entry.Path, ct);
                if (file is null) continue;
                var normalized = NormalizePeerIdentity(Encoding.UTF8.GetString(file.Content), peerId);
                var merge = new SqlitePeerMergeService(connections, relayPhoneChanges);
                var merged = await merge.MergePeerStateAsync(normalized.Json, now, ct);
                peerResults.Add(new PeerC2CPeerResult
                {
                    DeviceId = peerId,
                    GeneratedAt = normalized.GeneratedAt,
                    Merge = merged,
                });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                peerResults.Add(new PeerC2CPeerResult
                {
                    DeviceId = peerId,
                    Error = exception.Message,
                });
            }
        }

        if (peerResults.Any(peer => peer.Succeeded && peer.Merge.AppliedCount > 0))
        {
            try
            {
                revision = await AllocateEndpointRevisionAsync(deviceId, ct);
                await PublishAsync(uploadPath, now, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new PeerC2CRunResult
                {
                    UploadedPath = uploadPath,
                    PublishedRevision = revision,
                    Peers = peerResults,
                    Error = $"合并已完成，但再次发布本机端点失败：{exception.Message}",
                };
            }
        }

        return new PeerC2CRunResult
        {
            UploadedPath = uploadPath,
            PublishedRevision = revision,
            Peers = peerResults,
        };
    }

    private async Task PublishAsync(string uploadPath, DateTimeOffset now, CancellationToken ct)
    {
        var replication = new SqlitePeerReplicationService(connections);
        var json = await replication.ExportEndpointStateAsync(
            now.ToString("O", CultureInfo.InvariantCulture),
            ct);
        await remoteStore.PutAsync(
            uploadPath,
            Encoding.UTF8.GetBytes(json),
            "application/json; charset=utf-8",
            ct);
    }

    private async Task<int> AllocateEndpointRevisionAsync(string deviceId, CancellationToken ct)
    {
        await SqliteWriteGate.Instance.WaitAsync(ct);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(ct);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                await using var identity = connection.CreateCommand();
                identity.Transaction = transaction;
                identity.CommandText = "SELECT v FROM meta WHERE k='device_id'";
                var storedValue = await identity.ExecuteScalarAsync(ct);
                var stored = storedValue is null or DBNull
                    ? ""
                    : Convert.ToString(storedValue, CultureInfo.InvariantCulture) ?? "";
                if (!string.IsNullOrWhiteSpace(stored)
                    && !string.Equals(stored, deviceId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("本机 deviceId 与数据库身份不一致。");
                }

                if (string.IsNullOrWhiteSpace(stored))
                {
                    await using var insertIdentity = connection.CreateCommand();
                    insertIdentity.Transaction = transaction;
                    insertIdentity.CommandText = "INSERT INTO meta(k, v) VALUES('device_id', $value)";
                    insertIdentity.Parameters.AddWithValue("$value", deviceId);
                    await insertIdentity.ExecuteNonQueryAsync(ct);
                }

                await using var read = connection.CreateCommand();
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT MAX(
                      COALESCE((SELECT MAX(sync_rev) FROM items), 0),
                      COALESCE((SELECT CAST(v AS INTEGER) FROM meta WHERE k='peer_endpoint_rev'), 0))
                    """;
                var current = Convert.ToInt32(await read.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (current == int.MaxValue) throw new InvalidOperationException("端点修订号已耗尽。");
                var next = current + 1;

                await using var write = connection.CreateCommand();
                write.Transaction = transaction;
                write.CommandText = """
                    INSERT INTO meta(k, v) VALUES('peer_endpoint_rev', $value)
                    ON CONFLICT(k) DO UPDATE SET v=excluded.v
                    """;
                write.Parameters.AddWithValue("$value", next.ToString(CultureInfo.InvariantCulture));
                await write.ExecuteNonQueryAsync(ct);
                transaction.Commit();
                return next;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    private static NormalizedPeerState NormalizePeerIdentity(string json, string filePeerId)
    {
        PeerEndpointState state;
        try
        {
            state = JsonSerializer.Deserialize<PeerEndpointState>(json)
                    ?? throw new ArgumentException("端点文件为空。");
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("端点文件 JSON 无效。", exception);
        }

        if (!string.IsNullOrWhiteSpace(state.DeviceId)
            && !string.Equals(state.DeviceId, filePeerId, StringComparison.Ordinal))
        {
            throw new ArgumentException("端点文件 device_id 与文件名不一致。");
        }

        state = state with { DeviceId = filePeerId };
        return new NormalizedPeerState(JsonSerializer.Serialize(state), state.GeneratedAt);
    }

    private sealed record NormalizedPeerState(string Json, string GeneratedAt);
}
