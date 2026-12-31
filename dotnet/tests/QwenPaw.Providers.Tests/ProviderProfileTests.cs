using System.Net.Http.Headers;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class ProviderProfileTests
{
    [Fact]
    public async Task FallbackBuildsANewRequestWithoutPrimaryCredentials()
    {
        var keyA = "QWENPAW_TEST_" + Guid.NewGuid().ToString("N");
        var keyB = "QWENPAW_TEST_" + Guid.NewGuid().ToString("N");
        var first = Qwen with { Kind = ProviderKind.Anthropic, BaseUrl = "https://first.test", KeyVariable = keyA };
        var second = Qwen with { Id = "alt", Kind = ProviderKind.Gemini, BaseUrl = "https://second.test", KeyVariable = keyB };
        var handler = new ScriptedHandler(Json("{}", 404), Sse(
            """{"candidates":[{"content":{"parts":[{"text":"Success"}]},"finishReason":"STOP"}]}"""));
        using var client = new HttpClient(handler);
        try
        {
            Environment.SetEnvironmentVariable(keyA, "first-key");
            Environment.SetEnvironmentVariable(keyB, "second-key");
            var events = await Collect(new(client), Turn(first) with { Fallback = second });
            Assert.Equal("Success", events[^1].Message!.Text);
            Assert.Equal("first-key", handler.Requests[0].Headers["x-api-key"]);
            Assert.False(handler.Requests[0].Headers.ContainsKey("x-goog-api-key"));
            var fallback = handler.Requests[1];
            Assert.Equal("second.test", fallback.Uri.Host);
            Assert.False(fallback.Headers.ContainsKey("x-api-key"));
            Assert.False(fallback.Headers.ContainsKey("anthropic-version"));
            Assert.Equal("second-key", fallback.Headers["x-goog-api-key"]);
            Assert.DoesNotContain("first-key", fallback.Body.GetRawText());
            Assert.DoesNotContain("second-key", fallback.Body.GetRawText());
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyA, null);
            Environment.SetEnvironmentVariable(keyB, null);
        }
    }

    [Fact]
    public async Task RejectsHttpClientsWithSharedAuthenticationBeforeSending()
    {
        var handler = new ScriptedHandler();
        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret");
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new(client)));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexIsNeverDispatchedOnHttpTransport(bool fallback)
    {
        var codex = Qwen with { Id = "codex", Kind = ProviderKind.Codex, BaseUrl = "https://codex.test" };
        var handler = new ScriptedHandler(Json("{}", 404));
        using var client = new HttpClient(handler);
        var request = fallback ? Turn() with { Fallback = codex } : Turn(codex);
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new(client), request));
        Assert.Contains("Codex harness", error.Message);
        Assert.Equal(fallback ? 1 : 0, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.Host == "codex.test");
        await Assert.ThrowsAsync<ProviderException>(() => new AgentLoop(client).ListModelsAsync(codex));
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI)]
    [InlineData(ProviderKind.Responses)]
    public async Task SendsReasoningAndTierOnSupportedProtocols(ProviderKind kind)
    {
        var profile = Qwen with { Kind = kind, ReasoningEffort = "high", ServiceTier = "priority" };
        var handler = new ScriptedHandler(kind == ProviderKind.Responses
            ? Json("""{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"Done"}]}]}""")
            : Answer());
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(profile));
        var body = Assert.Single(handler.Requests).Body;
        Assert.Equal("priority", body.GetProperty("service_tier").GetString());
        Assert.Equal("high", kind == ProviderKind.Responses
            ? body.GetProperty("reasoning").GetProperty("effort").GetString()
            : body.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task DashScopeCanDisableThinking()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(Qwen with { ReasoningEffort = "off" }));
        Assert.False(Assert.Single(handler.Requests).Body.GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task OllamaSendsConfiguredContextSizeAndPredictionBudget()
    {
        var handler = new ScriptedHandler(NdJson("""{"message":{"content":"Done"},"done":true}"""));
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(Qwen with { Kind = ProviderKind.Ollama, BaseUrl = "http://localhost:11434", ContextSize = 16384, MaxTokens = 1024 }));
        var options = Assert.Single(handler.Requests).Body.GetProperty("options");
        Assert.Equal(16384, options.GetProperty("num_ctx").GetInt32());
        Assert.Equal(1024, options.GetProperty("num_predict").GetInt32());
    }
}
