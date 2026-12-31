using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Authorization.Tests;

/// <summary>A loopback-only fake protected resource and issuer. All credentials are synthetic.</summary>
internal sealed class LocalIssuer : IAsyncDisposable
{
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly Task _serving;

    internal Uri Root { get; }
    internal Uri Resource => new(Root, "/tools/mcp");
    internal CancellationToken Token => _stop.Token;
    internal ConcurrentQueue<Observation> Requests { get; } = new();
    internal bool RedirectEndpoint { get; set; }
    internal bool RedirectResource { get; set; }
    internal bool OmitChallenge { get; set; }
    internal bool UseOpenId { get; set; }

    internal LocalIssuer()
    {
        _server.Start();
        Root = new Uri("http://" + _server.LocalEndpoint + "/");
        _serving = ServeAsync();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var connection = await _server.AcceptTcpClientAsync(Token);
                using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(Token);
                if (line == null)
                    continue;
                var first = line.Split(' ');
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(Token) is { Length: > 0 } header)
                {
                    var pair = header.Split(':', 2);
                    headers[pair[0]] = pair[1].Trim();
                }
                var buffer = new char[int.Parse(headers.GetValueOrDefault("Content-Length", "0"))];
                if (buffer.Length > 0)
                    Assert.Equal(buffer.Length, await reader.ReadBlockAsync(buffer.AsMemory(), Token));
                var request = new Observation(first[0], new Uri(Root, first[1]), new string(buffer),
                    headers.GetValueOrDefault("Authorization"));
                Requests.Enqueue(request);
                await ReplyAsync(stream, request);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private Task ReplyAsync(Stream client, Observation request)
    {
        switch (request.Url.AbsolutePath)
        {
            case "/tools/mcp" when request.Authorization != null:
                if (RedirectResource)
                    return Respond("307 Temporary Redirect", new { }, "Location: " + Root + "leak\r\n");
                return Respond("200 OK", new { tools = new[] { "local" } });
            case "/tools/mcp":
                return Respond("401 Unauthorized", new { }, OmitChallenge ? "" :
                    $"WWW-Authenticate: Bearer realm=\"fixture, MCP\", resource_metadata=\"{Root}metadata\"\r\n");
            case "/metadata" or "/.well-known/oauth-protected-resource/tools/mcp":
                return Respond("200 OK", new { resource = Resource.AbsoluteUri, authorization_servers = new[] { Root + "tenant" } });
            case "/.well-known/oauth-authorization-server/tenant" when !UseOpenId:
            case "/tenant/.well-known/openid-configuration" when UseOpenId:
                return Respond("200 OK", new
                {
                    issuer = Root + "tenant", authorization_endpoint = Root + "authorize", token_endpoint = Root + "token",
                    registration_endpoint = Root + "register", token_endpoint_auth_methods_supported = new[] { "none" },
                    code_challenge_methods_supported = new[] { "S256" }
                });
            case "/register":
                return Respond("201 Created", new { client_id = "local-desktop", token_endpoint_auth_method = "none" });
            case "/authorize":
                var query = Observation.Parse(request.Url.Query);
                return Respond("302 Found", new { },
                    $"Location: {query["redirect_uri"]}?code=fake-code&state={query["state"]}\r\n");
            case "/token":
                if (RedirectEndpoint)
                    return Respond("307 Temporary Redirect", new { }, "Location: " + Root + "leak\r\n");
                return Respond("200 OK", new
                {
                    access_token = OAuthFixture.Access, refresh_token = OAuthFixture.Refresh, scope = "tools:read",
                    expires_in = 3600, token_type = "Bearer"
                });
            default:
                return Respond("404 Not Found", new { });
        }

        async Task Respond(string status, object payload, string headers = "")
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\n" +
                headers + $"Content-Length: {json.Length}\r\nConnection: close\r\n\r\n");
            await client.WriteAsync(head, Token);
            await client.WriteAsync(json, Token);
        }
    }

    internal async Task BrowserAsync(Uri url, CancellationToken token)
    {
        if (url.GetLeftPart(UriPartial.Authority) != Root.GetLeftPart(UriPartial.Authority))
            throw new InvalidOperationException();
        using var browser = new HttpClient(OAuthTransport.NewHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await browser.GetAsync(url, token);
        var callback = response.Headers.Location!;
        if (!callback.IsLoopback || callback.Scheme != "http")
            throw new InvalidOperationException();
        using var returned = await browser.GetAsync(callback, token);
        returned.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _server.Stop();
        try { await _serving.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { _stop.Dispose(); }
    }
}
