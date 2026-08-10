using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SiteWindows.App.Services;

/// <summary>
/// R1-补遗：WebDAV 同步配置门面。读取结果只暴露“是否已配置”，永不把已存用户名/密码交给 ViewModel；
/// 保存时空用户名/密码表示保留旧值，并只替换 config.json 的 webdav 节中的相关键。
/// </summary>
public sealed record SyncConfigSnapshot(
    string Url,
    bool HasStoredUsername,
    bool HasStoredPassword,
    bool IsEnabled);

public sealed class SyncConfigService
{
    private readonly string _path;

    public SyncConfigService(string path)
    {
        _path = path;
    }

    public SyncConfigSnapshot Load()
    {
        var root = ReadRoot();
        var webdav = root["webdav"] as JsonObject;
        if (webdav is null)
            return new SyncConfigSnapshot("", false, false, false);

        var url = ReadString(webdav, "url");
        var hasUsername = !string.IsNullOrWhiteSpace(ReadString(webdav, "username"));
        var hasPassword = !string.IsNullOrWhiteSpace(ReadString(webdav, "password"));
        var enabled = webdav["enabled"]?.GetValue<bool?>() == true;
        return new SyncConfigSnapshot(url, hasUsername, hasPassword, enabled);
    }

    public SyncConfigSnapshot Save(string url, string newUsername, string newPassword)
    {
        url = url.Trim();
        newUsername = newUsername.Trim();
        newPassword = newPassword.Trim();

        var root = ReadRoot();
        var oldWebdav = root["webdav"] as JsonObject;
        var existingUsername = oldWebdav is null ? "" : ReadString(oldWebdav, "username");
        var existingPassword = oldWebdav is null ? "" : ReadString(oldWebdav, "password");
        var usernameToStore = string.IsNullOrEmpty(newUsername) ? existingUsername : newUsername;
        var passwordToStore = string.IsNullOrEmpty(newPassword) ? existingPassword : newPassword;

        var enabled = url.Length > 0 && usernameToStore.Length > 0 && passwordToStore.Length > 0;
        if (enabled && !IsValidEndpoint(url))
            throw new InvalidOperationException("服务器地址无效：须为 HTTPS，或本机回环 HTTP 地址。");

        // 只覆盖 webdav 节中的指定键，保留 downlink_path / mobile_path / site_record_dir / data_dir 等其余键。
        // 必须深拷贝：JsonObject(IEnumerable<KeyValuePair<...>>) 会把仍挂在 root 上的子节点重新挂载，
        // System.Text.Json 抛 "The node already has a parent."（config.json 已有 webdav 节时必现）。
        var webdav = oldWebdav is null ? new JsonObject() : oldWebdav.DeepClone().AsObject();
        webdav["enabled"] = enabled;
        webdav["url"] = url;
        webdav["username"] = usernameToStore;
        webdav["password"] = passwordToStore;
        root["webdav"] = webdav;

        WriteAtomically(root);
        return new SyncConfigSnapshot(url, usernameToStore.Length > 0, passwordToStore.Length > 0, enabled);
    }

    private JsonObject ReadRoot()
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path)) return [];
        var parsed = JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8));
        return parsed as JsonObject
               ?? throw new JsonException("配置文件根节点必须是对象。");
    }

    private void WriteAtomically(JsonObject root)
    {
        if (string.IsNullOrWhiteSpace(_path))
            throw new InvalidOperationException("未配置 config.json 路径。");

        var directory = Path.GetDirectoryName(_path)
                        ?? throw new InvalidOperationException("config.json 路径无效。");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(
                temporary,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string ReadString(JsonObject source, string property) =>
        source[property]?.GetValue<string?>()?.Trim() ?? "";

    private static bool IsValidEndpoint(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        (uri.Scheme == "https" || uri.IsLoopback) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment);
}
