using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class LocalFolderRemoteStore : IRemoteStore
{
    private readonly string _rootDirectory;
    private readonly string _remoteRoot;

    public LocalFolderRemoteStore(string rootDirectory, string remoteRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _remoteRoot = RemotePath.Normalize(remoteRoot);
    }

    public bool IsWritable => false;

    public async Task<RemoteFile?> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        var localPath = ToLocalPath(path);
        if (!File.Exists(localPath))
        {
            return null;
        }

        var content = await File.ReadAllBytesAsync(localPath, cancellationToken);
        return new RemoteFile(RemotePath.Normalize(path), content, File.GetLastWriteTimeUtc(localPath));
    }

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var localPath = ToLocalPath(path);
        if (!Directory.Exists(localPath))
        {
            return Task.FromResult<IReadOnlyList<RemoteEntry>>(Array.Empty<RemoteEntry>());
        }

        var normalized = RemotePath.Normalize(path).TrimEnd('/');
        var entries = Directory.EnumerateFileSystemEntries(localPath)
            .Select(entry => new RemoteEntry(
                $"{normalized}/{Path.GetFileName(entry)}",
                Directory.Exists(entry),
                Directory.Exists(entry) ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry)))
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
        throw new InvalidOperationException("当前本地映射目录仅允许读取。");
    }

    private string ToLocalPath(string remotePath)
    {
        var relative = RemotePath.RelativeToRoot(remotePath, _remoteRoot);
        var candidate = Path.GetFullPath(Path.Combine(_rootDirectory, relative));
        if (!RemotePath.IsWithin(candidate, _rootDirectory))
        {
            throw new ArgumentException("远端路径不在允许根目录内。", nameof(remotePath));
        }

        return candidate;
    }
}

internal sealed class WebDavRemoteStore : IRemoteStore
{
    private readonly Uri _baseUri;
    private readonly HttpClient _httpClient;
    private readonly AuthenticationHeaderValue _authorization;

    public WebDavRemoteStore(string baseUrl, string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not "http" and not "https"
            || !string.IsNullOrWhiteSpace(baseUri.UserInfo))
        {
            throw new ArgumentException("WebDAV 地址无效。", nameof(baseUrl));
        }

        _baseUri = baseUri;
        _httpClient = new HttpClient();
        _authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
    }

    public bool IsWritable => true;

    public async Task<RemoteFile?> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response);
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new RemoteFile(RemotePath.Normalize(path), content, response.Content.Headers.LastModified);
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(new HttpMethod("PROPFIND"), path);
        request.Headers.Add("Depth", "1");
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return Array.Empty<RemoteEntry>();
        }

        EnsureSuccess(response);
        var xml = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            var requested = RemotePath.Normalize(path).TrimEnd('/');
            var document = XDocument.Parse(xml);
            return document.Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "response", StringComparison.OrdinalIgnoreCase))
                .Select(responseElement => ToRemoteEntry(responseElement, requested))
                .Where(entry => entry is not null)
                .Cast<RemoteEntry>()
                .ToArray();
        }
        catch (System.Xml.XmlException)
        {
            throw new InvalidOperationException("WebDAV 目录响应无法解析。");
        }
    }

    public async Task PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Put, path);
        request.Content = new ByteArrayContent(content.ToArray());
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        using var response = await SendAsync(request, cancellationToken);
        EnsureSuccess(response);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var normalized = RemotePath.Normalize(path);
        var escapedPath = string.Join(
            "/",
            normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var request = new HttpRequestMessage(
            method,
            new Uri($"{_baseUri.AbsoluteUri.TrimEnd('/')}/{escapedPath}", UriKind.Absolute));
        request.Headers.Authorization = _authorization;
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"WebDAV 连接失败（{exception.GetType().Name}）。");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode && response.StatusCode != (HttpStatusCode)207)
        {
            throw new InvalidOperationException($"WebDAV 请求失败（HTTP {(int)response.StatusCode}）。");
        }
    }

    private static RemoteEntry? ToRemoteEntry(XElement response, string requestedPath)
    {
        var href = response.Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "href", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        var decodedPath = Uri.UnescapeDataString(new Uri(href, UriKind.RelativeOrAbsolute).IsAbsoluteUri
            ? new Uri(href, UriKind.Absolute).AbsolutePath
            : href);
        var normalized = RemotePath.Normalize(decodedPath).TrimEnd('/');
        if (string.Equals(normalized, requestedPath, StringComparison.Ordinal))
        {
            return null;
        }

        var collection = response.Descendants().Any(element =>
            string.Equals(element.Name.LocalName, "collection", StringComparison.OrdinalIgnoreCase));
        var modifiedText = response.Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "getlastmodified", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        DateTimeOffset? modified = DateTimeOffset.TryParse(modifiedText, out var parsed) ? parsed : null;
        return new RemoteEntry(normalized, collection, modified);
    }
}

internal static class SyncConfigurationLoader
{
    public static ConfiguredSyncService Load(string configPath, string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        // CR-023B：先判存在。原先直接 ReadAllText，FileNotFoundException 一路穿透到
        // MainViewModel 的兜底 catch，被贴成「数据库打开失败」——库其实是好的。
        if (!File.Exists(configPath))
        {
            throw new SyncConfigurationException($"同步配置文件不存在：{configPath}");
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("同步配置格式无效。");
            }

            var root = document.RootElement;
            var configDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
            // site-console keeps its shared config at app/config.json but resolves relative
            // data_dir values from the project root. Preserve that convention while still
            // supporting a root-level config file for standalone deployments.
            var resolutionRoot = string.Equals(Path.GetFileName(configDirectory), "app", StringComparison.OrdinalIgnoreCase)
                ? Directory.GetParent(configDirectory)?.FullName ?? configDirectory
                : configDirectory;
            var siteRecordDirectory = ResolvePath(GetString(root, "site_record_dir"), resolutionRoot);
            var dataDirectory = ResolvePath(GetString(root, "data_dir"), resolutionRoot);
            var webDav = root.TryGetProperty("webdav", out var webDavValue)
                && webDavValue.ValueKind == JsonValueKind.Object
                ? webDavValue
                : default;
            var remoteRoot = "/工地记录";
            var options = new SyncOptions
            {
                RemoteRoot = remoteRoot,
                UplinkPath = $"{remoteRoot}/待办/上行.json",
                DownlinkPath = GetString(webDav, "downlink_path", $"{remoteRoot}/待办/下行.json"),
                MobileSnapshotPath = GetString(webDav, "mobile_path", $"{remoteRoot}/驾驶舱/手机快照.html"),
                DataDirectory = dataDirectory,
                SiteRecordDirectory = siteRecordDirectory,
            };

            var enabled = webDav.ValueKind == JsonValueKind.Object
                && webDav.TryGetProperty("enabled", out var enabledValue)
                && enabledValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                && enabledValue.GetBoolean();
            if (enabled)
            {
                var url = GetString(webDav, "url");
                var username = GetString(webDav, "username");
                var password = GetString(webDav, "password");
                if (string.IsNullOrWhiteSpace(url)
                    || string.IsNullOrWhiteSpace(username)
                    || string.IsNullOrWhiteSpace(password))
                {
                    throw new InvalidOperationException("WebDAV 已启用但配置不完整。");
                }

                return new ConfiguredSyncService(new WebDavRemoteStore(url, username, password), options);
            }

            if (string.IsNullOrWhiteSpace(siteRecordDirectory))
            {
                throw new InvalidOperationException("本地工地记录目录未配置。");
            }

            return new ConfiguredSyncService(
                new LocalFolderRemoteStore(siteRecordDirectory, remoteRoot),
                options);
        }
        catch (JsonException exception)
        {
            throw new SyncConfigurationException($"同步配置无法解析：{configPath}", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 存在但读不出来（占用、权限、坏扇区）同样是配置问题，不是数据库问题。
            throw new SyncConfigurationException($"同步配置无法读取：{configPath}", exception);
        }
    }

    private static string GetString(JsonElement element, string name, string fallback = "") =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? fallback
            : fallback;

    private static string ResolvePath(string value, string configDirectory)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(configDirectory, value));
    }
}

internal sealed record ConfiguredSyncService(IRemoteStore RemoteStore, SyncOptions Options);

internal static class RemotePath
{
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("远端路径包含不允许的相对段。", nameof(path));
        }

        return "/" + string.Join('/', segments);
    }

    public static string RelativeToRoot(string path, string root)
    {
        var normalizedPath = Normalize(path);
        var normalizedRoot = Normalize(root).TrimEnd('/');
        if (!normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal)
            && !string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal))
        {
            throw new ArgumentException("远端路径不在允许根目录内。", nameof(path));
        }

        return normalizedPath.Length == normalizedRoot.Length
            ? ""
            : normalizedPath[(normalizedRoot.Length + 1)..].Replace('/', Path.DirectorySeparatorChar);
    }

    public static bool IsWithin(string candidate, string root)
    {
        var normalizedCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
