using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class OpenAiCompatibleClient : IAiClient
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly AiConfiguration _configuration;
    private readonly HttpClient _httpClient;
    private readonly AiRuleFallback _fallback;

    private OpenAiCompatibleClient(
        AiConfiguration configuration,
        IReadOnlyList<AiSiteDictionaryEntry> siteDictionary,
        HttpMessageHandler? httpMessageHandler)
    {
        _configuration = configuration;
        _fallback = new AiRuleFallback(siteDictionary);
        _httpClient = httpMessageHandler is null
            ? new HttpClient()
            : new HttpClient(httpMessageHandler, disposeHandler: true);
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    public bool IsConfigured => _configuration.IsConfigured;

    public static IAiClient FromConfig(
        string configPath,
        IReadOnlyList<AiSiteDictionaryEntry> siteDictionary,
        HttpMessageHandler? httpMessageHandler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(siteDictionary);
        return new OpenAiCompatibleClient(
            AiConfigurationLoader.Load(configPath),
            siteDictionary.ToArray(),
            httpMessageHandler);
    }

    public async Task<bool> TestAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return false;
        }

        await SendContentAsync(
            "连通性测试。只回复“连接正常”。",
            "测试连接",
            cancellationToken);
        return true;
    }

    public async Task<AiPrefillSuggestion> PrefillAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsConfigured)
        {
            return _fallback.Prefill(text);
        }

        var content = await SendContentAsync(
            "为工地事项给出待补全建议。只返回 JSON 对象，字段为 category/site_area/linked_node/next_action/due_at/remind_at；未知填空字符串。",
            JsonSerializer.Serialize(new { text }, RequestJsonOptions),
            cancellationToken);
        return ParsePrefill(content);
    }

    public async Task<AiSniffSuggestion> SniffAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsConfigured)
        {
            return _fallback.Sniff(text);
        }

        var content = await SendContentAsync(
            "从录入文本嗅探时间、提前量和周期措辞。只返回 JSON 对象，字段为 due_at/remind_at/lead_days/recurrence_rule/suspected_recurrence。时间用 ISO8601 +08:00。",
            JsonSerializer.Serialize(new { text }, RequestJsonOptions),
            cancellationToken);
        return ParseSniff(content);
    }

    public async Task<AiReviewSuggestion> ReviewAsync(
        string statisticsSummary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statisticsSummary);
        if (!IsConfigured)
        {
            return _fallback.Review();
        }

        var content = await SendContentAsync(
            "根据工地问题统计给出一句判读。只返回 JSON 对象 {\"review\":\"...\"}。",
            JsonSerializer.Serialize(new { statistics_summary = statisticsSummary }, RequestJsonOptions),
            cancellationToken);
        return ParseReview(content);
    }

    public async Task<IReadOnlyList<AiRecurrenceSuggestion>> SuggestRecurrenceAsync(
        IReadOnlyList<RecentTaskSummary> recentTasks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recentTasks);
        if (!IsConfigured)
        {
            return Array.Empty<AiRecurrenceSuggestion>();
        }

        var content = await SendContentAsync(
            "从近期任务识别疑似周期模式。只返回 JSON 对象，suggestions 数组元素包含 template 对象、rule、lead_days、reason；规则仅允许 weekly:MON…SUN/monthly:1…31/monthly:last-MON…SUN。",
            JsonSerializer.Serialize(new { recent_tasks = recentTasks }, RequestJsonOptions),
            cancellationToken);
        return ParseRecurrenceSuggestions(content);
    }

    public async Task<IReadOnlyList<ObligationSuggestion>> ScanObligationsAsync(
        IReadOnlyList<DailyTextInput> texts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (!IsConfigured)
        {
            return _fallback.ScanObligations(texts);
        }

        var content = await SendContentAsync(
            "识别文本中的隐含义务。只返回 JSON 对象，suggestions 数组元素包含 text_id/text/keyword/label，label 固定为“疑似待办”。",
            JsonSerializer.Serialize(new { texts }, RequestJsonOptions),
            cancellationToken);
        return ParseObligationSuggestions(content);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    public override string ToString() =>
        $"OpenAiCompatibleClient(IsConfigured={IsConfigured}, ModelConfigured={!string.IsNullOrWhiteSpace(_configuration.Model)})";

    private async Task<string> SendContentAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _configuration.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _configuration.ApiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                model = _configuration.Model,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt },
                },
                temperature = 0,
            }, RequestJsonOptions),
            Encoding.UTF8,
            "application/json");

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new AiClientException(
                    AiErrorKind.HttpStatus,
                    $"AI 服务返回 HTTP {(int)response.StatusCode}。");
            }

            var responseText = await ReadBoundedResponseAsync(response.Content, cancellationToken);
            return ExtractAssistantContent(responseText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            throw new AiClientException(AiErrorKind.Timeout, "AI 请求超时。");
        }
        catch (HttpRequestException)
        {
            throw new AiClientException(AiErrorKind.Connection, "AI 服务连接失败。");
        }
    }

    private const int MaxAiResponseChars = 1 * 1024 * 1024;

    /// <summary>Nit 7：AI 响应体设硬上限 —— 服务端行为异常时不允许无界读入内存。</summary>
    private static async Task<string> ReadBoundedResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[4096];
        var total = 0;
        var builder = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxAiResponseChars)
            {
                throw new AiClientException(AiErrorKind.InvalidResponse, $"AI 响应超过 {MaxAiResponseChars / 1024} KiB 上限。");
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    private static string ExtractAssistantContent(string responseText)    {
        try
        {
            using var document = JsonDocument.Parse(responseText);
            var choices = document.RootElement.GetProperty("choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw InvalidResponse();
            }

            var content = choices[0].GetProperty("message").GetProperty("content");
            if (content.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(content.GetString()))
            {
                throw InvalidResponse();
            }

            return content.GetString()!;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw InvalidResponse();
        }
    }

    private static AiPrefillSuggestion ParsePrefill(string content)
    {
        using var document = ParseContentObject(content);
        var root = document.RootElement;
        return new AiPrefillSuggestion(
            GetString(root, "category"),
            GetString(root, "site_area"),
            GetString(root, "linked_node"),
            GetString(root, "next_action"),
            GetString(root, "due_at"),
            GetString(root, "remind_at"),
            "ai");
    }

    private static AiSniffSuggestion ParseSniff(string content)
    {
        using var document = ParseContentObject(content);
        var root = document.RootElement;
        return new AiSniffSuggestion(
            GetString(root, "due_at"),
            GetString(root, "remind_at"),
            GetNullableInt(root, "lead_days"),
            GetString(root, "recurrence_rule"),
            GetBoolean(root, "suspected_recurrence"),
            "ai");
    }

    private static AiReviewSuggestion ParseReview(string content)
    {
        using var document = ParseContentObject(content);
        var review = GetString(document.RootElement, "review");
        if (string.IsNullOrWhiteSpace(review))
        {
            throw InvalidResponse();
        }

        return new AiReviewSuggestion(review, "ai");
    }

    private static IReadOnlyList<AiRecurrenceSuggestion> ParseRecurrenceSuggestions(string content)
    {
        using var document = ParseContentObject(content);
        var suggestions = GetArray(document.RootElement, "suggestions");
        var result = new List<AiRecurrenceSuggestion>();
        foreach (var element in suggestions.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("template", out var template)
                || template.ValueKind is not JsonValueKind.Object and not JsonValueKind.String)
            {
                throw InvalidResponse();
            }

            result.Add(new AiRecurrenceSuggestion(
                template.ValueKind == JsonValueKind.String ? template.GetString() ?? "" : template.GetRawText(),
                GetString(element, "rule"),
                GetNullableInt(element, "lead_days") ?? 0,
                GetString(element, "reason"),
                "ai"));
        }

        return result;
    }

    private static IReadOnlyList<ObligationSuggestion> ParseObligationSuggestions(string content)
    {
        using var document = ParseContentObject(content);
        var suggestions = GetArray(document.RootElement, "suggestions");
        var result = new List<ObligationSuggestion>();
        foreach (var element in suggestions.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw InvalidResponse();
            }

            result.Add(new ObligationSuggestion(
                GetString(element, "text_id"),
                GetString(element, "text"),
                GetString(element, "keyword"),
                "疑似待办",
                "ai"));
        }

        return result;
    }

    private static JsonDocument ParseContentObject(string content)
    {
        try
        {
            var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw InvalidResponse();
            }

            return document;
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static JsonElement GetArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }

        return value;
    }

    private static string GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return "";
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw InvalidResponse();
        }

        return value.GetString()?.Trim() ?? "";
    }

    private static int? GetNullableInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw InvalidResponse();
        }

        return result;
    }

    private static bool GetBoolean(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return false;
        }

        if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            throw InvalidResponse();
        }

        return value.GetBoolean();
    }

    private static AiClientException InvalidResponse() =>
        new(AiErrorKind.InvalidResponse, "AI 响应格式无效。");
}

internal static class AiConfigurationLoader
{
    public static AiConfiguration Load(string configPath)
    {
        if (!File.Exists(configPath))
        {
            return AiConfiguration.Disabled;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("ai", out var ai)
                || ai.ValueKind != JsonValueKind.Object)
            {
                return AiConfiguration.Disabled;
            }

            var enabled = ai.TryGetProperty("enabled", out var enabledValue)
                && enabledValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                && enabledValue.GetBoolean();
            var baseUrl = GetString(ai, "base_url");
            var model = GetString(ai, "model");
            var apiKey = GetString(ai, "api_key");
            if (!enabled
                || string.IsNullOrWhiteSpace(baseUrl)
                || string.IsNullOrWhiteSpace(model)
                || string.IsNullOrWhiteSpace(apiKey))
            {
                return AiConfiguration.Disabled;
            }

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
                || baseUri.Scheme is not "http" and not "https"
                || (baseUri.Scheme == "http" && !baseUri.IsLoopback)
                || !string.IsNullOrEmpty(baseUri.UserInfo)
                || !string.IsNullOrEmpty(baseUri.Query)
                || !string.IsNullOrEmpty(baseUri.Fragment)
                || !IsSafeBearerToken(apiKey))
            {
                throw new AiClientException(AiErrorKind.InvalidConfiguration, "AI 配置无效。");
            }

            var endpointText = baseUri.AbsoluteUri.TrimEnd('/');
            if (!endpointText.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                endpointText += "/chat/completions";
            }

            return new AiConfiguration(true, new Uri(endpointText), model, apiKey);
        }
        catch (JsonException)
        {
            throw new AiClientException(AiErrorKind.InvalidConfiguration, "AI 配置文件格式无效。");
        }
        catch (IOException)
        {
            throw new AiClientException(AiErrorKind.InvalidConfiguration, "AI 配置文件读取失败。");
        }
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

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

            if (paddingStarted
                || !(char.IsAsciiLetterOrDigit(character)
                     || character is '-' or '.' or '_' or '~' or '+' or '/'))
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}

internal sealed class AiConfiguration
{
    public static AiConfiguration Disabled { get; } = new(false, null, "", "");

    public AiConfiguration(bool isConfigured, Uri? endpoint, string model, string apiKey)
    {
        IsConfigured = isConfigured;
        Endpoint = endpoint;
        Model = model;
        ApiKey = apiKey;
    }

    public bool IsConfigured { get; }
    public Uri? Endpoint { get; }
    public string Model { get; }
    public string ApiKey { get; }
}
