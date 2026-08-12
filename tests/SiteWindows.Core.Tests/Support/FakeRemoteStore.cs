using System.Text;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests.Support;

internal sealed class FakeRemoteStore : IRemoteStore
{
    private readonly Dictionary<string, RemoteFile> _files = new(StringComparer.Ordinal);

    public bool IsWritable { get; set; } = true;

    public List<RemotePut> Puts { get; } = [];

    public string? FailNextPutMessage { get; set; }

    /// <summary>一次性按路径定向失败：命中则本次 PUT 抛错并清除标记（用于只让快照/下行之一失败）。</summary>
    public string? FailNextPutContainingPath { get; set; }

    public void SetText(string path, string content) =>
        _files[Normalize(path)] = new RemoteFile(Normalize(path), Encoding.UTF8.GetBytes(content), null);

    public void Remove(string path) => _files.Remove(Normalize(path));

    public Task<RemoteFile?> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _files.TryGetValue(Normalize(path), out var file);
        return Task.FromResult(file);
    }

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Normalize(path).TrimEnd('/');
        var entries = _files.Keys
            .Where(file => file.StartsWith(root + "/", StringComparison.Ordinal))
            .Select(file =>
            {
                var relative = file[(root.Length + 1)..];
                var firstSegment = relative.Split('/', 2)[0];
                var isFile = !relative.Contains('/');
                return new { Path = $"{root}/{firstSegment}", IsDirectory = !isFile };
            })
            .Distinct()
            .Select(x => new RemoteEntry(x.Path, x.IsDirectory, LastModified: null))
            .Cast<RemoteEntry>()
            .ToArray();
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(entries);
    }

    public Task PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsWritable)
        {
            throw new InvalidOperationException("fake remote is read-only");
        }

        if (FailNextPutMessage is { } message)
        {
            FailNextPutMessage = null;
            throw new InvalidOperationException(message);
        }

        if (FailNextPutContainingPath is { } marker && path.Contains(marker, StringComparison.Ordinal))
        {
            FailNextPutContainingPath = null;
            throw new InvalidOperationException($"fake remote rejected put containing {marker}");
        }

        var normalized = Normalize(path);
        var bytes = content.ToArray();
        _files[normalized] = new RemoteFile(normalized, bytes, null);
        Puts.Add(new RemotePut(normalized, bytes, contentType));
        return Task.CompletedTask;
    }

    private static string Normalize(string path) => "/" + path.Trim().TrimStart('/').Replace('\\', '/');

    internal sealed record RemotePut(string Path, byte[] Content, string ContentType);
}
