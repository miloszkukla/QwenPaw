using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Mcp.Tests;

internal sealed class HttpPeer : HttpMessageHandler
{
    internal static readonly StreamableHttpMcpServer Server = new("remote", new Uri("https://mcp.invalid/tools"));

    internal bool Legacy { get; init; }
    internal bool RepeatCursor { get; set; }
    internal bool Ambiguous { get; set; }
    internal bool BlockCall { get; set; }
    internal bool BlockDiscovery { get; set; }
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal List<string> Methods { get; } = [];
    internal string? Authorization { get; private set; }
    internal string? CustomHeader { get; private set; }
    internal string? Session { get; private set; }
    internal string? NameHeader { get; private set; }
    internal string? RegionHeader { get; private set; }
    internal JsonElement Call { get; private set; }
    internal bool Deleted { get; private set; }
    internal bool Disposed { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Delete)
        {
            Deleted = Header(request, "Mcp-Session-Id") == "test-session";
            return new(HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Post || request.RequestUri != Server.Endpoint)
            return new(HttpStatusCode.BadRequest);

        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        var message = document.RootElement;
        var method = message.GetProperty("method").GetString()!;
        Methods.Add(method);
        if (!message.TryGetProperty("id", out var id))
            return new(HttpStatusCode.Accepted);

        if ((BlockCall && method == "tools/call") || (BlockDiscovery && method == "tools/list"))
        {
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }

        if (Legacy && method == "server/discover")
        {
            var error = new { code = -32601, message = "Unknown method" };
            return Reply(new { jsonrpc = "2.0", id, error });
        }

        object result = method switch
        {
            "server/discover" => new
            {
                supportedVersions = new[] { "2026-07-28" },
                capabilities = new { tools = new { } },
                ttlMs = 0,
                cacheScope = "private"
            },
            "initialize" => new
            {
                protocolVersion = "2025-11-25",
                serverInfo = new { name = "offline-http", version = "1" },
                capabilities = new { tools = new { } }
            },
            "tools/list" => Page(message),
            "tools/call" => Echo(request, message.GetProperty("params")),
            _ => throw new InvalidOperationException(method)
        };

        var response = Reply(new { jsonrpc = "2.0", id, result }, stream: method == "tools/call");
        if (method == "initialize")
            response.Headers.Add("Mcp-Session-Id", "test-session");
        return response;
    }

    private object Page(JsonElement request)
    {
        var next = request.TryGetProperty("params", out var parameters) &&
            parameters.TryGetProperty("cursor", out var cursor) && cursor.GetString() == "page-2";
        var tool = new
        {
            name = next ? (Ambiguous ? "echo" : "delete") : "mcp__remote__echo",
            description = "test tool",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    region = new Dictionary<string, string> { ["type"] = "string", ["x-mcp-header"] = "Region" }
                }
            },
            outputSchema = new { type = "object" }
        };
        return new { tools = new[] { tool }, nextCursor = !next || RepeatCursor ? "page-2" : null, ttlMs = 0, cacheScope = "private" };
    }

    private object Echo(HttpRequestMessage request, JsonElement parameters)
    {
        Call = parameters.Clone();
        Authorization = Header(request, "Authorization");
        CustomHeader = Header(request, "X-Custom");
        Session = Header(request, "Mcp-Session-Id");
        NameHeader = Header(request, "Mcp-Name");
        RegionHeader = Header(request, "Mcp-Param-Region");
        var text = parameters.GetProperty("arguments").GetProperty("text").GetString();
        return new
        {
            isError = text == "error",
            content = new[] { new { type = "text", text } },
            structuredContent = new { text }
        };
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? values.Single() : null;

    private static HttpResponseMessage Reply(object envelope, bool stream = false)
    {
        var json = JsonSerializer.Serialize(envelope);
        return new(HttpStatusCode.OK)
        {
            Content = stream
                ? new StringContent($"event: message\ndata: {json}\n\n", Encoding.UTF8, "text/event-stream")
                : new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}
