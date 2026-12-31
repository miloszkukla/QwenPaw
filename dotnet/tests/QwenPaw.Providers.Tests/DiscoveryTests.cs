using System.Net;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class DiscoveryTests
{
    [Fact]
    public async Task DashScopeFollowsNativeDirectoryAndFiltersCapabilities()
    {
        var handler = new ScriptedHandler(
            Json("""{"success":true,"output":{"total":3,"models":[{"model":"chat","capabilities":["TG"]},{"model":"embedding","capabilities":["Embedding"]}]}}"""),
            Json("""{"success":true,"output":{"total":3,"models":[{"model":"vision","capabilities":["VU"]}]}}"""));
        using var client = new HttpClient(handler);
        var models = await new AgentLoop(client).ListModelsAsync(Qwen);
        Assert.Equal(["chat", "vision"], models);
        Assert.Equal("/api/v1/models?page_no=1&page_size=100", handler.Requests[0].Uri.PathAndQuery);
        Assert.Equal("/api/v1/models?page_no=2&page_size=100", handler.Requests[1].Uri.PathAndQuery);
    }

    [Fact]
    public async Task DashScopeOlderGatewaysFallBackToCompatibleDiscovery()
    {
        var handler = new ScriptedHandler(Json("{}", 404), Json("""{"data":[{"id":"qwen-plus"},{"id":"qwen-plus"}]}"""));
        using var client = new HttpClient(handler);
        Assert.Equal(["qwen-plus"], await new AgentLoop(client).ListModelsAsync(Qwen));
        Assert.Equal("/compatible-mode/v1/models", handler.Requests[1].Uri.AbsolutePath);
    }

    [Fact]
    public async Task RepeatedDirectoryPageIsAnError()
    {
        const string page = """{"output":{"total":2,"models":[{"model":"example"}]}}""";
        var handler = new ScriptedHandler(Json(page), Json(page));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<ProviderException>(() => new AgentLoop(client).ListModelsAsync(Qwen));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(ProviderKind.Ollama, "", "/api/tags", """{"models":[{"name":"chat-model"}]}""", "Authorization")]
    [InlineData(ProviderKind.Ollama, "/api", "/api/tags", """{"models":[{"model":"chat-model"}]}""", "Authorization")]
    [InlineData(ProviderKind.Ollama, "/v1/", "/v1/models", """{"data":[{"id":"chat-model"}]}""", "Authorization")]
    [InlineData(ProviderKind.OpenAI, "/v1", "/v1/models", """{"data":[{"id":"chat-model"}]}""", "Authorization")]
    [InlineData(ProviderKind.Responses, "/v1", "/v1/models", """{"data":[{"id":"chat-model"}]}""", "Authorization")]
    [InlineData(ProviderKind.Anthropic, "", "/v1/models", """{"data":[{"id":"chat-model"}]}""", "x-api-key")]
    [InlineData(ProviderKind.Gemini, "/v1beta", "/v1beta/models", """{"models":[{"name":"models/chat-model"},{"name":"models/embed","supportedGenerationMethods":["embedContent"]}]}""", "x-goog-api-key")]
    public async Task ListsModelsAndUsesProviderSpecificCredentialHeaders(ProviderKind kind,
        string root, string resource, string payload, string keyHeader)
    {
        var variable = "QWENPAW_TEST_" + Guid.NewGuid().ToString("N");
        var profile = Qwen with { BaseUrl = "https://example.test" + root, Kind = kind, KeyVariable = variable };
        var handler = new ScriptedHandler(Json(payload));
        using var client = new HttpClient(handler);
        try
        {
            Environment.SetEnvironmentVariable(variable, "test-credential");
            var models = await new AgentLoop(client).ListModelsAsync(profile);
            Assert.Equal(["chat-model"], models);
            var request = Assert.Single(handler.Requests);
            Assert.Equal("GET", request.Method);
            Assert.Equal(resource, request.Uri.PathAndQuery);
            Assert.Equal(keyHeader == "Authorization" ? "Bearer test-credential" : "test-credential", request.Headers[keyHeader]);
            Assert.Empty(client.DefaultRequestHeaders);
            Assert.DoesNotContain("test-credential", request.Uri.AbsoluteUri);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(ProviderKind.Gemini, """{"models":[],"nextPageToken":"a&b"}""", """{"models":[{"name":"models/final"}]}""", "?pageToken=a%26b")]
    [InlineData(ProviderKind.Anthropic, """{"data":[],"has_more":true,"last_id":"a&b"}""", """{"data":[{"id":"final"}]}""", "?after_id=a%26b")]
    public async Task DiscoveryEncodesOpaqueCursors(ProviderKind kind, string first, string second, string query)
    {
        var profile = Qwen with { BaseUrl = "https://example.test", Kind = kind };
        var handler = new ScriptedHandler(Json(first), Json(second));
        using var client = new HttpClient(handler);
        Assert.Equal(["final"], await new AgentLoop(client).ListModelsAsync(profile));
        Assert.Equal(query, handler.Requests[1].Uri.Query);
    }

    [Theory]
    [InlineData("https://user:password@example.test/v1")]
    [InlineData("https://example.test/v1?api_key=hidden")]
    [InlineData("https://example.test/v1#fragment")]
    [InlineData("ftp://example.test")]
    [InlineData("garbage")]
    public async Task RejectsUnsafeBaseUrlsBeforeNetworkAccess(string url)
    {
        var handler = new ScriptedHandler();
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            new AgentLoop(client).ListModelsAsync(Qwen with { BaseUrl = url }));
        Assert.DoesNotContain(url, error.ToString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingEnvironmentVariableDoesNotMakeAnAnonymousRequest()
    {
        var handler = new ScriptedHandler();
        using var client = new HttpClient(handler);
        var profile = Qwen with { KeyVariable = "QWENPAW_MISSING_" + Guid.NewGuid().ToString("N") };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new(client), Turn(profile)));
        Assert.Contains("environment variable", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task HttpErrorBodyDoesNotEscape()
    {
        var handler = new ScriptedHandler(Json("""{"error":{"message":"secret from request or server"}}""", 401));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<ProviderException>(() => new AgentLoop(client).ListModelsAsync(Qwen));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Single(handler.Requests);
    }
}
