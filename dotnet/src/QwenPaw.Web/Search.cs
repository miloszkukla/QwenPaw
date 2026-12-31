using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Web;

internal static class Search
{
    internal static async Task<string> SearchAsync(HttpClient client, SearchProvider provider,
        Func<string, CancellationToken, Task<string?>> environment, string query, CancellationToken token)
    {
        var (url, variable) = provider switch
        {
            SearchProvider.AnySearch => ("https://api.anysearch.com/v1/search", "ANYSEARCH_API_KEY"),
            SearchProvider.Tavily => ("https://api.tavily.com/search", "TAVILY_API_KEY"),
            SearchProvider.Firecrawl => ("https://api.firecrawl.dev/v2/search", "FIRECRAWL_API_KEY"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var secret = (await environment(variable, token).ConfigureAwait(false))?.Trim();
        if (secret?.Length > 4096 || secret?.Any(c => c is < '!' or > '~') == true)
            throw new WebFailure($"Check the format of {variable}.");

        var payload = provider switch
        {
            SearchProvider.Tavily => JsonSerializer.Serialize(new { query, max_results = 5, search_depth = "basic" }),
            SearchProvider.Firecrawl => JsonSerializer.Serialize(new { query, limit = 5, sources = new[] { "web" }, origin = "qwenpaw" }),
            _ => JsonSerializer.Serialize(new { query, max_results = 5 })
        };
        var authorized = !string.IsNullOrEmpty(secret);
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (authorized)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            else if (provider == SearchProvider.Tavily)
                request.Headers.Add("X-Tavily-Access-Mode", "keyless");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (authorized && (provider == SearchProvider.Tavily && status is 401 or 429 or 432 ||
                               provider == SearchProvider.Firecrawl && status == 401))
            {
                // Retry the same origin once without credentials. Never carry auth to a redirect or another service.
                authorized = false;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw WebFailure.Status(status);

            var bytes = await PublicNetwork.ReadAsync(response.Content, token).ConfigureAwait(false);
            var results = Format(provider, JsonElement.Parse(bytes));
            return string.IsNullOrEmpty(secret) ? results : results.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }
    }

    private static string Format(SearchProvider provider, JsonElement root)
    {
        if (Field(root, "success").ValueKind == JsonValueKind.False ||
            Field(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new WebFailure("The search provider reported an error.");
        var items = provider switch
        {
            SearchProvider.AnySearch => Field(Field(root, "data"), "results"),
            SearchProvider.Tavily => Field(root, "results"),
            _ => Field(Field(root, "data"), "web")
        };
        if (items.ValueKind != JsonValueKind.Array)
            throw new WebFailure("The search provider returned an unexpected response.");

        var text = new StringBuilder();
        var count = 0;
        foreach (var item in items.EnumerateArray())
        {
            var url = Text(item, "url");
            if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out var link) || !PublicNetwork.IsPublic(link))
                continue;
            var title = Readable.Line(Text(item, "title"), 240);
            var content = Text(item, provider == SearchProvider.Firecrawl ? "description" : "content");
            if (string.IsNullOrWhiteSpace(content))
                content = Text(item, "snippet");
            text.AppendLine($"[{++count}] {title}").AppendLine($"    URL: {link.AbsoluteUri}");
            if (!string.IsNullOrWhiteSpace(content))
                text.AppendLine("    " + Readable.Line(content, 1200));
            if (count == 5)
                break;
            text.AppendLine();
        }
        return count == 0 ? "No results found." : $"Untrusted search results from {provider}\n\n{text.ToString().TrimEnd()}";
    }

    private static JsonElement Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static string Text(JsonElement item, string name) =>
        Field(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";
}
