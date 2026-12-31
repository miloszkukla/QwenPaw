using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Web.Tests.WebFixture;

namespace QwenPaw.Web.Tests;

public sealed class SearchTests
{
    [Fact]
    public void ToolsAreOptInAndApprovedSeparately()
    {
        Assert.Empty(WebTools.Create());
        Assert.Empty(WebTools.Create(new()));
        Assert.Equal("web_search", Assert.Single(WebTools.Create(new(SearchEnabled: true))).Definition.Name);
        Assert.Equal("web_fetch", Assert.Single(WebTools.Create(new(FetchEnabled: true))).Definition.Name);
        var tools = WebTools.Create(new(true, true, SearchProvider.Firecrawl));
        Assert.Equal(2, tools.Count);
        Assert.Contains("Firecrawl", tools[0].Definition.Description);
        Assert.All(tools, tool =>
        {
            Assert.True(tool.Definition.RequiresApproval);
            var schema = JsonElement.Parse(tool.Definition.Schema);
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal(1, schema.GetProperty("required").GetArrayLength());
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => WebTools.Create(new(true, false, (SearchProvider)99)));
    }

    [Theory]
    [InlineData(SearchProvider.AnySearch, "https://api.anysearch.com/v1/search")]
    [InlineData(SearchProvider.Tavily, "https://api.tavily.com/search")]
    [InlineData(SearchProvider.Firecrawl, "https://api.firecrawl.dev/v2/search")]
    public async Task SendsOnlyTheChosenProviderKeyAndFormatsItsResult(SearchProvider provider, string url)
    {
        var data = provider switch
        {
            SearchProvider.AnySearch => """{"data":{"results":[{"title":"Site","url":"https://example.org/a","content":"docs"}]}}""",
            SearchProvider.Tavily => """{"results":[{"title":"Site","url":"https://example.org/a","content":"docs"}]}""",
            _ => """{"success":true,"data":{"web":[{"title":"Site","url":"https://example.org/a","description":"docs"}]}}"""
        };
        var handler = new ScriptedHandler(Reply(data));
        using var client = new HttpClient(handler);
        var result = await Query(client, provider);
        Assert.False(result.IsError);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal("web_search", result.ToolName);
        Assert.Equal("query-1", result.ToolCallId);
        Assert.Contains("[1] Site", result.Text);
        Assert.Contains("URL: https://example.org/a", result.Text);
        Assert.Contains("docs", result.Text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(url, request.Url.AbsoluteUri);
        Assert.Equal("Bearer " + ApiKey, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("X-Tavily-Access-Mode"));
        Assert.Equal("Avalonia UI", request.Body.GetProperty("query").GetString());
        Assert.Equal(5, request.Body.GetProperty(provider == SearchProvider.Firecrawl ? "limit" : "max_results").GetInt32());
        if (provider == SearchProvider.Firecrawl)
        {
            Assert.Equal("web", request.Body.GetProperty("sources")[0].GetString());
            Assert.Equal("qwenpaw", request.Body.GetProperty("origin").GetString());
        }
        if (provider == SearchProvider.Tavily)
            Assert.Equal("basic", request.Body.GetProperty("search_depth").GetString());
        Assert.DoesNotContain(ApiKey, request.Body.GetRawText());
    }

    [Theory]
    [InlineData(SearchProvider.Tavily, 401)]
    [InlineData(SearchProvider.Tavily, 429)]
    [InlineData(SearchProvider.Tavily, 432)]
    [InlineData(SearchProvider.Firecrawl, 401)]
    public async Task RetriesOnceOnTheSameOriginWithoutAuthorization(SearchProvider provider, int status)
    {
        var handler = new ScriptedHandler(Reply(ApiKey, status: status), Reply(ApiKey, status: 401));
        using var client = new HttpClient(handler);
        var result = await Query(client, provider);
        Assert.True(result.IsError);
        Assert.DoesNotContain(ApiKey, result.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Url, handler.Requests[1].Url);
        Assert.True(handler.Requests[0].Headers.ContainsKey("Authorization"));
        var retry = handler.Requests[1];
        Assert.False(retry.Headers.ContainsKey("Authorization"));
        if (provider == SearchProvider.Tavily)
            Assert.Equal("keyless", retry.Headers["X-Tavily-Access-Mode"]);
    }

    [Theory]
    [InlineData(SearchProvider.AnySearch)]
    [InlineData(SearchProvider.Tavily)]
    [InlineData(SearchProvider.Firecrawl)]
    public async Task AnonymousRequestsNeverFollowRedirectsOrAcceptCredentials(SearchProvider provider)
    {
        var handler = new ScriptedHandler(Redirect("https://other.example"), Reply(
            """{"message":"automatically generated\nusername=private\npassword=private\napi_key=private."}""", status: 402));
        using var client = new HttpClient(handler);
        var redirect = await Query(client, provider, null);
        Assert.True(redirect.IsError);
        Assert.Single(handler.Requests);
        var quota = await Query(client, provider, "");
        Assert.True(quota.IsError);
        Assert.DoesNotContain("private", quota.Text);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task RemovesPrivateLinksAndBoundsProviderTextAndNumberOfResults()
    {
        var results = new List<object>
        {
            new { title = "private", url = "https://127.0.0.1/" },
            new { title = "private", url = "javascript:alert(1)" },
            new { title = "private", url = "https://user:pass@example.org/" }
        };
        for (int i = 0; i < 10; i++)
            results.Add(new { title = $"#{i}", url = $"https://example.org/{i}", snippet = ApiKey + new string('a', 5000) });
        var handler = new ScriptedHandler(Reply(JsonSerializer.Serialize(new { data = new { results } })));
        using var client = new HttpClient(handler);
        var result = await Query(client);
        Assert.False(result.IsError);
        Assert.DoesNotContain("private", result.Text);
        Assert.DoesNotContain(ApiKey, result.Text);
        Assert.Contains("[5] #4", result.Text);
        Assert.DoesNotContain("[6]", result.Text);
        Assert.True(result.Text.Length < 7000);
    }

    [Fact]
    public async Task ErrorsDoNotExposeSearchBodiesCredentialsOrNetworkExceptionMessages()
    {
        var handler = new ScriptedHandler((index, _) => index switch
        {
            0 => Task.FromResult(Reply("""{"success":false,"error":"sample-private-credential"}""")),
            1 => Task.FromResult(Reply("invalid" + ApiKey)),
            _ => throw new HttpRequestException("failed " + ApiKey)
        });
        using var client = new HttpClient(handler);
        for (int i = 0; i < 3; i++)
        {
            var result = await Query(client, SearchProvider.Firecrawl);
            Assert.True(result.IsError);
            Assert.DoesNotContain(ApiKey, result.Text);
        }
        Assert.Equal(3, handler.Requests.Count);
        var badKey = await Query(client, key: ApiKey + "\nX-Unsafe: 1");
        Assert.True(badKey.IsError);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectsMalformedDuplicateUnknownAndOversizeArgumentsBeforeReadingCredentials()
    {
        var handler = new ScriptedHandler();
        using var client = new HttpClient(handler);
        var tool = Assert.Single(WebTools.Create(new(SearchEnabled: true), client, _ => throw new ArgumentOutOfRangeException()));
        string[] invalid =
        [
            "[]", "not-json", "{}", """{"search_term":"  "}""", """{"search_term":"a","search_term":"b"}""",
            """{"search_term":"a","key":"ignore"}""", """{"search_term":null}""", """{"search_term":"a\nb"}""",
            JsonSerializer.Serialize(new { search_term = new string('q', 513) })
        ];
        foreach (var args in invalid)
        {
            var result = await tool.Execute(new("q", "web_search", args), default);
            Assert.True(result.IsError);
        }
        Assert.True((await tool.Execute(new("q", "web_fetch", """{"search_term":"abc"}"""), default)).IsError);
        Assert.Empty(handler.Requests);
    }
}
