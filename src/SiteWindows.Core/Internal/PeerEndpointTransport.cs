using System.Globalization;
using System.Text;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class PeerEndpointTransport(IRemoteStore remoteStore, SyncOptions options) : IPeerEndpointTransport
{
    private string EndpointFolder => $"{options.RemoteRoot.TrimEnd('/', '\\')}/端点";

    public async Task<PeerExchangeResult> ExchangeAsync(
        IPeerReplicationService peerService,
        string deviceId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        if (!remoteStore.IsWritable)
        {
            return new PeerExchangeResult { Error = "远端存储为只读，无法交换端点文件。" };
        }

        var generatedAt = Now();
        string json;
        try
        {
            json = await peerService.ExportEndpointStateAsync(generatedAt, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PeerExchangeResult { Error = $"导出本机端点状态失败：{exception.Message}" };
        }

        var uploadPath = $"{EndpointFolder}/{deviceId}.json";
        try
        {
            await remoteStore.PutAsync(
                uploadPath,
                Encoding.UTF8.GetBytes(json),
                "application/json; charset=utf-8",
                ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PeerExchangeResult { Error = $"上传本机端点文件失败：{exception.Message}" };
        }

        IReadOnlyList<RemoteEntry> entries;
        try
        {
            entries = await remoteStore.ListAsync(EndpointFolder, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PeerExchangeResult
            {
                UploadedPath = uploadPath,
                Error = $"列取端点目录失败：{exception.Message}",
            };
        }

        var summaries = new List<PeerStateSummary>();
        foreach (var entry in entries.Where(entry => !entry.IsDirectory))
        {
            var fileName = Path.GetFileName(entry.Path.TrimEnd('/', '\\'));
            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, $"{deviceId}.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var file = await remoteStore.GetAsync(entry.Path, ct);
                if (file is null)
                {
                    continue;
                }

                var peerJson = Encoding.UTF8.GetString(file.Content);
                var summary = await peerService.ParsePeerStateAsync(peerJson, ct);
                summaries.Add(summary);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                summaries.Add(new PeerStateSummary
                {
                    DeviceId = $"{fileName}(解析失败)",
                    GeneratedAt = exception.Message,
                });
            }
        }

        return new PeerExchangeResult
        {
            UploadedPath = uploadPath,
            PeerSummaries = summaries,
        };
    }

    private static string Now() => DateTimeOffset.UtcNow
        .ToOffset(TimeSpan.FromHours(8))
        .ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
}
