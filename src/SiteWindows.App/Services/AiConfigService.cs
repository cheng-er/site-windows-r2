using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SiteWindows.App.Services;

/// <summary>
/// W4-F 的 AI 配置门面。读取结果只暴露“是否已有密钥”，永不把已存密钥交给 ViewModel；
/// 保存时空密钥表示保留旧值，并只替换 config.json 的 ai 节。
/// </summary>
public sealed record AiConfigurationSnapshot(
    string BaseUrl,
    string Model,
    bool HasStoredKey,
    bool IsEnabled);

public sealed class AiConfigService
{
    private readonly string _path;

    public AiConfigService(string path)
    {
        _path = path;
    }

    public AiConfigurationSnapshot Load()
    {
        var root = ReadRoot();
        var ai = root["ai"] as JsonObject;
        if (ai is null) return new AiConfigurationSnapshot("", "", false, false);

        var baseUrl = ReadString(ai, "base_url");
        var model = ReadString(ai, "model");
        var hasKey = !string.IsNullOrWhiteSpace(ReadString(ai, "api_key"));
        var enabled = ai["enabled"]?.GetValue<bool?>() == true;
        return new AiConfigurationSnapshot(baseUrl, model, hasKey, enabled);
    }

    public AiConfigurationSnapshot Save(string baseUrl, string model, string newApiKey)
    {
        baseUrl = baseUrl.Trim();
        model = model.Trim();
        newApiKey = newApiKey.Trim();

        var root = ReadRoot();
        var oldAi = root["ai"] as JsonObject;
        var existingKey = oldAi is null ? "" : ReadString(oldAi, "api_key");
        var keyToStore = string.IsNullOrEmpty(newApiKey) ? existingKey : newApiKey;
        var enabled = baseUrl.Length > 0 && model.Length > 0 && keyToStore.Length > 0;
        if (enabled && !IsValidEndpoint(baseUrl))
            throw new InvalidOperationException("Base URL 无效：须为 HTTPS，或本机回环 HTTP 地址。");
        if (enabled && !IsSafeBearerToken(keyToStore))
            throw new InvalidOperationException("密钥格式无效。");

        root["ai"] = new JsonObject
        {
            ["enabled"] = enabled,
            ["base_url"] = baseUrl,
            ["model"] = model,
            ["api_key"] = keyToStore,
        };
        WriteAtomically(root);
        return new AiConfigurationSnapshot(baseUrl, model, keyToStore.Length > 0, enabled);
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

    private static bool IsSafeBearerToken(string value)
    {
        var paddingStarted = false;
        foreach (var character in value)
        {
            if (character == '=')
            {
                paddingStarted = true;
                continue;
            }
            if (paddingStarted || !(char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/'))
                return false;
        }
        return true;
    }
}
