using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Mcp.Tests;

/// <summary>A transport-only peer. Its URI is never opened by the system HTTP handler.</summary>
internal sealed class CatalogPeer : HttpMessageHandler
{
    internal const string FirstUri = "notes://project/First%20Page";
    internal const string SecondUri = "file:///synthetic/document.md";
    internal const string FirstPrompt = "summarize";
    internal const string SecondPrompt = "blank";

    internal List<(string Method, JsonElement Parameters)> Requests { get; } = [];
    internal Func<string, JsonElement, object?>? Reply { get; set; }
    internal Func<string, HttpContent?>? RawContent { get; set; }
    internal string? BlockMethod { get; set; }
    internal bool StreamResults { get; set; }
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Disposed { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri != HttpPeer.Server.Endpoint || request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Unexpected test transport target.");
        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        var message = document.RootElement;
        string method = message.GetProperty("method").GetString()!;
        if (!message.TryGetProperty("id", out var id))
            return new(HttpStatusCode.Accepted);
        var parameters = message.TryGetProperty("params", out var supplied) ? supplied.Clone() : JsonElement.Parse("{}");
        Requests.Add((method, parameters));
        if (method == BlockMethod)
        {
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        if (RawContent?.Invoke(method) is { } content)
            return new(HttpStatusCode.OK) { Content = content };
        var result = Reply?.Invoke(method, parameters) ?? Respond(method, parameters);
        string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
        return new(HttpStatusCode.OK)
        {
            Content = StreamResults && method != "server/discover"
                ? new StringContent($"event: message\ndata: {json}\n\n", Encoding.UTF8, "text/event-stream")
                : new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    internal static object Respond(string method, JsonElement parameters)
    {
        bool second = parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("cursor", out var cursor) && cursor.GetString() == "page-2";
        return method switch
        {
            "server/discover" => new
            {
                supportedVersions = new[] { "2026-07-28" },
                capabilities = new { resources = new { }, prompts = new { } },
                ttlMs = 0, cacheScope = "private"
            },
            "resources/list" => new
            {
                resources = new[]
                {
                    new
                    {
                        uri = second ? SecondUri : FirstUri, name = "Notes", title = second ? "Second" : "First",
                        description = "Read these notes", mimeType = "text/plain", size = 25
                    }
                },
                nextCursor = second ? null : "page-2", ttlMs = 0, cacheScope = "private"
            },
            "prompts/list" => new
            {
                prompts = new[]
                {
                    new
                    {
                        name = second ? SecondPrompt : FirstPrompt, title = "Review",
                        description = "Preview the supplied topic",
                        arguments = second ? [] : new[]
                        {
                            new { name = "topic", required = true, description = "Subject" },
                            new { name = "style", required = false, description = "Style" }
                        }
                    }
                },
                nextCursor = second ? null : "page-2", ttlMs = 0, cacheScope = "private"
            },
            "resources/read" => Data(parameters.GetProperty("uri").GetString()!),
            "prompts/get" => Prompt(parameters.GetProperty("arguments")),
            _ => throw new InvalidOperationException("Unexpected method " + method)
        };
    }

    private static object Data(string uri) => new
    {
        contents = new object[]
        {
            new { uri, mimeType = "text/plain", text = "Local fixture 猫" },
            new { uri, mimeType = "application/octet-stream", blob = "AQID" }
        },
        ttlMs = 0, cacheScope = "private"
    };

    private static object Prompt(JsonElement arguments) => new
    {
        description = "A prompt for inspection",
        messages = new object[]
        {
            new { role = "user", content = new { type = "text", text = arguments.TryGetProperty("topic", out var topic) ? topic.GetString() : "none" } },
            new { role = "assistant", content = new { type = "image", mimeType = "image/png", data = "AQID" } },
            new { role = "user", content = new { type = "audio", mimeType = "audio/ogg", data = "BAU=" } },
            new { role = "user", content = new { type = "resource", resource = new { uri = FirstUri, text = "Embedded" } } },
            new { role = "user", content = new { type = "resource_link", uri = SecondUri, name = "Link", size = 20 } }
        }
    };

    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}
