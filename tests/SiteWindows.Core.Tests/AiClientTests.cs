using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class AiClientTests
{
    [TestMethod]
    public async Task ConfiguredClient_ParsesAllSuggestionResponsesAndKeepsKeyOnlyInAuthorizationHeader()
    {
        const string secret = "w4-secret-sentinel";
        using var config = TemporaryAiConfig.Create(enabled: true, apiKey: secret);
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson(ChatResponse("连接正常"));
        handler.EnqueueJson(ChatResponse("""
            {"category":"质量","site_area":"二号基坑","linked_node":"N-2","next_action":"周五复查","due_at":"2026-08-14T18:00:00+08:00","remind_at":"2026-08-12T18:00:00+08:00"}
            """));
        handler.EnqueueJson(ChatResponse("""
            {"due_at":"2026-08-14T18:00:00+08:00","remind_at":"2026-08-12T18:00:00+08:00","lead_days":2,"recurrence_rule":"weekly:FRI","suspected_recurrence":true}
            """));
        handler.EnqueueJson(ChatResponse("{\"review\":\"质量问题本月上升，重点看二号基坑。\"}"));
        handler.EnqueueJson(ChatResponse("""
            {"suggestions":[{"template":{"text":"周例会","biz_type":"会议","priority":"跟进","tags":["周期"]},"rule":"weekly:MON","lead_days":1,"reason":"连续四周出现"}]}
            """));
        handler.EnqueueJson(ChatResponse("""
            {"suggestions":[{"text_id":"d1","text":"请协调外部单位","keyword":"协调义务","label":"模型自由标签"}]}
            """));
        using var client = new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
            config.Path,
            Array.Empty<AiSiteDictionaryEntry>(),
            handler);

        Assert.IsTrue(await client.TestAsync());
        var prefill = await client.PrefillAsync("检查二号基坑");
        var sniff = await client.SniffAsync("每周五复查，提前两天");
        var review = await client.ReviewAsync("本月质量问题 8 条");
        var recurrences = await client.SuggestRecurrenceAsync(new[]
        {
            new RecentTaskSummary("周例会", "2026-08-04T09:00:00+08:00", "已闭环"),
        });
        var obligations = await client.ScanObligationsAsync(new[]
        {
            new DailyTextInput("d1", "请协调外部单位"),
        });

        Assert.AreEqual("ai", prefill.Source);
        Assert.AreEqual("质量", prefill.Category);
        Assert.AreEqual("N-2", prefill.LinkedNode);
        Assert.AreEqual(2, sniff.LeadDays);
        Assert.AreEqual("weekly:FRI", sniff.RecurrenceRule);
        Assert.IsTrue(sniff.SuspectedRecurrence);
        Assert.AreEqual("质量问题本月上升，重点看二号基坑。", review.Text);
        Assert.AreEqual("ai", review.Source);
        Assert.AreEqual(1, recurrences.Count);
        Assert.AreEqual("weekly:MON", recurrences[0].Rule);
        Assert.AreEqual(1, obligations.Count);
        Assert.AreEqual("疑似待办", obligations[0].Label);
        Assert.AreEqual("ai", obligations[0].Source);

        Assert.AreEqual(6, handler.CallCount);
        Assert.AreEqual("Bearer", handler.AuthorizationScheme);
        Assert.AreEqual(secret, handler.AuthorizationParameter);
        Assert.IsTrue(handler.RequestBodies.All(body => !body.Contains(secret, StringComparison.Ordinal)));
        Assert.IsTrue(handler.RequestUris.All(uri => uri.AbsoluteUri == "https://ai.example/v1/chat/completions"));
        AssertDoesNotContainSecret(client.ToString() ?? "", secret);
    }

    [TestMethod]
    public async Task MissingCredentials_UsesRuleFallbackForEveryCapabilityAndNeverTouchesNetwork()
    {
        using var config = TemporaryAiConfig.Create(enabled: true, apiKey: "");
        var handler = new FakeHttpMessageHandler();
        using var client = new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
            config.Path,
            new[] { new AiSiteDictionaryEntry("N-2", "二号基坑") },
            handler);
        const string text = "二号基坑每周五前提交周报，提前两天通知相关人员";

        Assert.IsFalse(await client.TestAsync());
        var prefill = await client.PrefillAsync(text);
        var sniff = await client.SniffAsync(text);
        var review = await client.ReviewAsync("问题 3 条");
        var recurrences = await client.SuggestRecurrenceAsync(Array.Empty<RecentTaskSummary>());
        var obligations = await client.ScanObligationsAsync(new[]
        {
            new DailyTextInput("today-1", text),
            new DailyTextInput("today-2", "今日天气晴"),
        });

        Assert.AreEqual(0, handler.CallCount);
        Assert.AreEqual("rule", prefill.Source);
        Assert.AreEqual("二号基坑", prefill.SiteArea);
        Assert.AreEqual("N-2", prefill.LinkedNode);
        StringAssert.Contains(prefill.NextAction, "提交");
        Assert.AreEqual("weekly:FRI", sniff.RecurrenceRule);
        Assert.AreEqual(2, sniff.LeadDays);
        var dueAt = DateTimeOffset.Parse(sniff.DueAt);
        var remindAt = DateTimeOffset.Parse(sniff.RemindAt);
        Assert.AreEqual(DayOfWeek.Friday, dueAt.DayOfWeek);
        Assert.AreEqual(TimeSpan.FromDays(2), dueAt - remindAt);
        Assert.AreEqual("未配置 AI，仅数字统计", review.Text);
        Assert.AreEqual("rule", review.Source);
        Assert.AreEqual(0, recurrences.Count);
        Assert.AreEqual(1, obligations.Count);
        Assert.AreEqual("疑似待办", obligations[0].Label);
        Assert.AreEqual("rule", obligations[0].Source);
    }

    [TestMethod]
    public async Task NetworkFailures_AreNormalizedAndNeverExposeTheApiKey()
    {
        const string secret = "never-leak-this-key";
        using var config = TemporaryAiConfig.Create(enabled: true, apiKey: secret);
        var handler = new FakeHttpMessageHandler();
        handler.Enqueue(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent($"upstream echoed {secret}"),
        }));
        handler.Enqueue(_ => throw new TaskCanceledException($"transport carried {secret}"));
        using var client = new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
            config.Path,
            Array.Empty<AiSiteDictionaryEntry>(),
            handler);

        var httpFailure = await Assert.ThrowsExceptionAsync<AiClientException>(() => client.TestAsync());
        var timeout = await Assert.ThrowsExceptionAsync<AiClientException>(() => client.PrefillAsync("测试"));

        Assert.AreEqual(AiErrorKind.HttpStatus, httpFailure.Kind);
        Assert.AreEqual("AI 服务返回 HTTP 503。", httpFailure.Message);
        Assert.AreEqual(AiErrorKind.Timeout, timeout.Kind);
        Assert.AreEqual("AI 请求超时。", timeout.Message);
        AssertDoesNotContainSecret(httpFailure.ToString(), secret);
        AssertDoesNotContainSecret(timeout.ToString(), secret);
        AssertDoesNotContainSecret(client.ToString() ?? "", secret);
        Assert.IsTrue(handler.RequestBodies.All(body => !body.Contains(secret, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void UnsafeRemoteHttpEndpoint_IsRejectedBeforeAnyRequestAndNeverExposesTheApiKey()
    {
        const string secret = "unsafe-http-secret";
        using var config = TemporaryAiConfig.Create(
            enabled: true,
            apiKey: secret,
            baseUrl: "http://ai.example/v1");
        var handler = new FakeHttpMessageHandler();

        var failure = Assert.ThrowsException<AiClientException>(() =>
            new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
                config.Path,
                Array.Empty<AiSiteDictionaryEntry>(),
                handler));

        Assert.AreEqual(AiErrorKind.InvalidConfiguration, failure.Kind);
        Assert.AreEqual("AI 配置无效。", failure.Message);
        Assert.AreEqual(0, handler.CallCount);
        AssertDoesNotContainSecret(failure.ToString(), secret);
    }

    [TestMethod]
    public void UnsafeApiKeyHeaderCharacters_AreRejectedWithoutLeakingOrSendingTheKey()
    {
        const string secret = "header-secret-sentinel";
        using var config = TemporaryAiConfig.Create(
            enabled: true,
            apiKey: secret + "\r\nInjected: true");
        var handler = new FakeHttpMessageHandler();

        var failure = Assert.ThrowsException<AiClientException>(() =>
            new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
                config.Path,
                Array.Empty<AiSiteDictionaryEntry>(),
                handler));

        Assert.AreEqual(AiErrorKind.InvalidConfiguration, failure.Kind);
        Assert.AreEqual("AI 配置无效。", failure.Message);
        Assert.AreEqual(0, handler.CallCount);
        AssertDoesNotContainSecret(failure.ToString(), secret);
    }

    [TestMethod]
    public async Task MalformedSuggestionElementsAndBoolean_AreNormalizedAsInvalidResponse()
    {
        using var config = TemporaryAiConfig.Create(enabled: true, apiKey: "valid-test-key");
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson(ChatResponse("{\"suggestions\":[null]}"));
        handler.EnqueueJson(ChatResponse("{\"suspected_recurrence\":\"yes\"}"));
        using var client = new SiteWindows.Core.SiteWindowsCoreFactory().CreateAiClientFromConfig(
            config.Path,
            Array.Empty<AiSiteDictionaryEntry>(),
            handler);

        var malformedElement = await Assert.ThrowsExceptionAsync<AiClientException>(() =>
            client.ScanObligationsAsync(Array.Empty<DailyTextInput>()));
        var malformedBoolean = await Assert.ThrowsExceptionAsync<AiClientException>(() =>
            client.SniffAsync("每周巡检"));

        Assert.AreEqual(AiErrorKind.InvalidResponse, malformedElement.Kind);
        Assert.AreEqual("AI 响应格式无效。", malformedElement.Message);
        Assert.AreEqual(AiErrorKind.InvalidResponse, malformedBoolean.Kind);
        Assert.AreEqual("AI 响应格式无效。", malformedBoolean.Message);
        Assert.AreEqual(2, handler.CallCount);
    }

    private static string ChatResponse(string content) => JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new { message = new { content } },
        },
    });

    private static void AssertDoesNotContainSecret(string text, string secret) =>
        Assert.IsFalse(text.Contains(secret, StringComparison.Ordinal), text);

    private sealed class TemporaryAiConfig : IDisposable
    {
        private readonly string _directory;

        private TemporaryAiConfig(string directory, string path)
        {
            _directory = directory;
            Path = path;
        }

        public string Path { get; }

        public static TemporaryAiConfig Create(
            bool enabled,
            string apiKey,
            string baseUrl = "https://ai.example/v1")
        {
            var directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SiteWindows.Core.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, "config.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                ai = new
                {
                    enabled,
                    base_url = baseUrl,
                    model = "test-model",
                    api_key = apiKey,
                },
            }), Encoding.UTF8);
            return new TemporaryAiConfig(directory, path);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>>> _responses = new();

        public int CallCount { get; private set; }
        public string AuthorizationScheme { get; private set; } = "";
        public string AuthorizationParameter { get; private set; } = "";
        public List<string> RequestBodies { get; } = [];
        public List<Uri> RequestUris { get; } = [];

        public void Enqueue(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) =>
            _responses.Enqueue(response);

        public void EnqueueJson(string json) => Enqueue(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            AuthorizationScheme = request.Headers.Authorization?.Scheme ?? "";
            AuthorizationParameter = request.Headers.Authorization?.Parameter ?? "";
            RequestUris.Add(request.RequestUri!);
            RequestBodies.Add(request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_responses.Count == 0)
            {
                throw new AssertFailedException("Unexpected real/network-like AI request.");
            }

            return await _responses.Dequeue()(request);
        }
    }
}
