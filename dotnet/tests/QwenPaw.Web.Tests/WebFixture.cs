using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Web.Tests;

internal static class WebFixture
{
    internal const string ApiKey = "sample-private-credential";

    internal static HttpResponseMessage Reply(string payload, string mime = "application/json", int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(payload, Encoding.UTF8, mime) };

    internal static HttpResponseMessage Redirect(string url, int status = 302) =>
        new((HttpStatusCode)status) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };

    internal static Task<ChatMessage> Query(HttpClient client, SearchProvider provider = SearchProvider.AnySearch,
        string? key = ApiKey, CancellationToken token = default)
    {
        var tools = WebTools.Create(new(SearchEnabled: true, Provider: provider), client,
            variable => variable == provider.ToString().ToUpperInvariant() + "_API_KEY" ? key : throw new InvalidOperationException());
        return Assert.Single(tools).Execute(new("query-1", "web_search", """{"search_term":"  Avalonia UI  "}"""), token);
    }

    internal static Task<ChatMessage> Page(HttpClient client, string url = "https://example.org/docs/",
        CancellationToken token = default)
    {
        var tools = WebTools.Create(new(FetchEnabled: true), client, _ => throw new InvalidOperationException());
        return Assert.Single(tools).Execute(new("page-1", "web_fetch", JsonSerializer.Serialize(new { url })), token);
    }
}

internal sealed record Captured(string Method, Uri Url, JsonElement Body, Dictionary<string, string> Headers);

internal sealed class ScriptedHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    internal List<Captured> Requests { get; } = [];

    internal ScriptedHandler(params HttpResponseMessage[] responses)
        : this((i, _) => Task.FromResult(responses[i])) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(pair => pair.Key, pair => string.Join(", ", pair.Value),
            StringComparer.OrdinalIgnoreCase);
        var body = request.Content == null ? default :
            JsonElement.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        Requests.Add(new(request.Method.Method, request.RequestUri!, body, headers));
        return await send(Requests.Count - 1, cancellationToken);
    }
}
