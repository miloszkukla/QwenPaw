using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace QwenPaw.Hub.Tests;

public sealed class HubSocketTests : IAsyncLifetime
{
    private const string Status = "Hub is online. Model inference and external tools are disabled.";
    private const string Document = "/api/workspace/file-content?path=private.md";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-sockets-");
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.Zero
    });
    private readonly PawHub _hub;
    private readonly WebApplication _app;
    private readonly CancellationTokenSource _deadline;
    private CancellationToken Token => _deadline.Token;

    public HubSocketTests()
    {
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _deadline.CancelAfter(TimeSpan.FromSeconds(45));
        _hub = new PawHub(_root.FullName, LocalHubRuntime.LaunchAsync);
        _app = _hub.Build(port: 0);
    }

    public async ValueTask InitializeAsync()
    {
        await _app.StartAsync(Token);
        var endpoint = new Uri(Assert.Single(_app.Urls));
        Assert.Equal("127.0.0.1", endpoint.Host);
        _http.BaseAddress = endpoint;
    }

    private async Task<(string UserId, string Token)> SignInAsync(string name, bool admin = false)
    {
        string password = Guid.NewGuid().ToString("N");
        var user = admin ? _hub.Accounts.InitializeAdmin(name, password) : _hub.Accounts.CreateUser(name, password);
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = name, password }, Token);
        login.EnsureSuccessStatusCode();
        var result = await login.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(user.UserId, result.GetProperty("user").GetProperty("user_id").GetString());
        return (user.UserId, result.GetProperty("token").GetString()!);
    }

    private async Task<JsonElement> CallAsync(string bearer, string path, HttpMethod? method = null,
        object? body = null, HttpStatusCode expected = HttpStatusCode.OK, Uri? endpoint = null)
    {
        var url = new Uri(endpoint ?? _http.BaseAddress!, path);
        Assert.Equal("127.0.0.1", url.Host);
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null)
            request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, Token);
        Assert.Equal(expected, response.StatusCode);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<JsonElement>(Token) : default;
    }

    private async Task<(string Chat, string Run)> ChatAsync(string session, string prompt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/console/chat")
        {
            Content = JsonContent.Create(new { session_id = "same", user_id = "same", prompt })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        string chat = Assert.Single(response.Headers.GetValues("X-QwenPaw-Chat-Id"));
        string run = Assert.Single(response.Headers.GetValues("X-QwenPaw-Run-Id"));

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        var events = new List<JsonElement>();
        while (await reader.ReadLineAsync(Token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                events.Add(JsonSerializer.Deserialize<JsonElement>(line.AsSpan(6)));
        }
        // A fast status response can coalesce its text delta into the saved message.
        Assert.Contains(events, e => e.TryGetProperty("object", out var kind) && kind.GetString() == "message");
        var final = events[^1];
        Assert.Equal("response", final.GetProperty("object").GetString());
        Assert.Equal("completed", final.GetProperty("status").GetString());
        Assert.Equal(run, final.GetProperty("id").GetString());
        var message = Assert.Single(final.GetProperty("output").EnumerateArray());
        var text = Assert.Single(message.GetProperty("content").EnumerateArray());
        Assert.Equal(Status, text.GetProperty("text").GetString());
        return (chat, run);
    }

    [Fact]
    public async Task SamePathsAndSessionIdsRemainPrivateAcrossSocketsAndRestart()
    {
        var first = await SignInAsync("owner", admin: true);
        var second = await SignInAsync("member");
        Assert.Empty(_hub.Profiles.List());

        await CallAsync(first.Token, Document, HttpMethod.Put, new { content = "first user's note" });
        await CallAsync(second.Token, Document, expected: HttpStatusCode.NotFound);
        await CallAsync(second.Token, Document, HttpMethod.Put, new { content = "second user's note" });
        Assert.Equal("first user's note", (await CallAsync(first.Token, Document)).GetProperty("content").GetString());
        Assert.Equal("second user's note", (await CallAsync(second.Token, Document)).GetProperty("content").GetString());

        var a = await ChatAsync(first.Token, "First private prompt");
        var b = await ChatAsync(second.Token, "Second private prompt");
        Assert.NotEqual(a.Chat, b.Chat);
        Assert.NotEqual(a.Run, b.Run);
        await CallAsync(second.Token, $"/api/runs/{a.Run}", expected: HttpStatusCode.NotFound);
        await CallAsync(first.Token, $"/api/chats/{b.Chat}", expected: HttpStatusCode.NotFound);

        string oldToken;
        CancellationToken previous, unaffected;
        using (var left = await _hub.Profiles.AcquireAsync(first.UserId, Token))
        using (var right = await _hub.Profiles.AcquireAsync(second.UserId, Token))
        {
            Assert.NotEqual(left.Endpoint, right.Endpoint);
            Assert.NotEqual(left.ApiToken, right.ApiToken);
            oldToken = left.ApiToken;
            previous = left.Stopping;
            unaffected = right.Stopping;
            await CallAsync(left.ApiToken, Document, endpoint: left.Endpoint);
            await CallAsync(right.ApiToken, Document, endpoint: right.Endpoint);
            await CallAsync(left.ApiToken, Document, expected: HttpStatusCode.Unauthorized, endpoint: right.Endpoint);
            await CallAsync(first.Token, Document, expected: HttpStatusCode.Unauthorized, endpoint: left.Endpoint);
            await CallAsync(left.ApiToken, Document, expected: HttpStatusCode.Unauthorized);
        }

        var restarted = await CallAsync(first.Token, "/api/hub/me/runtime/restart", HttpMethod.Post);
        Assert.Equal("running", restarted.GetProperty("status").GetString());
        Assert.True(previous.IsCancellationRequested);
        Assert.False(unaffected.IsCancellationRequested);
        using var fresh = await _hub.Profiles.AcquireAsync(first.UserId, Token);
        Assert.NotEqual(oldToken, fresh.ApiToken);
        await CallAsync(oldToken, Document, expected: HttpStatusCode.Unauthorized, endpoint: fresh.Endpoint);
        Assert.Equal("first user's note", (await CallAsync(first.Token, Document)).GetProperty("content").GetString());
        var run = await CallAsync(first.Token, $"/api/runs/{a.Run}");
        Assert.Equal(a.Chat, run.GetProperty("chat_id").GetString());
        Assert.Equal("completed", run.GetProperty("status").GetString());
        await CallAsync(second.Token, $"/api/runs/{a.Run}", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task StatusOnlyRuntimeRejectsShellAndExternalProviderSelection()
    {
        var owner = await SignInAsync("owner", admin: true);
        var models = await CallAsync(owner.Token, "/api/models");
        var model = Assert.Single(models.EnumerateArray());
        Assert.Equal("hub-status", model.GetProperty("id").GetString());
        Assert.Equal("hub-status", model.GetProperty("model").GetString());
        await CallAsync(owner.Token, "/api/agents/default", HttpMethod.Put, new { shell_enabled = true },
            HttpStatusCode.Forbidden);
        await CallAsync(owner.Token, "/api/models/active", HttpMethod.Put,
            new { provider_id = "external", model = "other" }, HttpStatusCode.NotFound);
        var agent = await CallAsync(owner.Token, "/api/agents/default");
        Assert.False(agent.GetProperty("shell_enabled").GetBoolean());
        Assert.Equal("hub-status", agent.GetProperty("provider_id").GetString());
        await ChatAsync(owner.Token, "Return a different answer");

        // A stopped profile containing an unexpected provider must fail closed on the next launch.
        var stopped = await CallAsync(owner.Token, "/api/hub/me/runtime/stop", HttpMethod.Post);
        string root = Path.Combine(_root.FullName, "profiles", stopped.GetProperty("profile_id").GetString()!);
        using (var store = new QwenPaw.Storage.PawStore(root))
            store.SaveProvider(new QwenPaw.Core.ProviderProfile("external", "Unapproved",
                QwenPaw.Core.ProviderKind.OpenAI, "http://127.0.0.1:1", "other"));
        await CallAsync(owner.Token, "/api/hub/me/runtime/start", HttpMethod.Post, expected: HttpStatusCode.Conflict);
        Assert.Equal("failed", _hub.Profiles.Get(owner.UserId).Status);
    }

    [Fact]
    public async Task ShutdownDrainsARealRuntimeAndClosesBothListeners()
    {
        var owner = await SignInAsync("owner", admin: true);
        await CallAsync(owner.Token, "/api/agents/default");
        Uri endpoint;
        CancellationToken stopping;
        using (var lease = await _hub.Profiles.AcquireAsync(owner.UserId, Token))
        {
            endpoint = lease.Endpoint;
            stopping = lease.Stopping;
            Assert.Equal("127.0.0.1", endpoint.Host);
            await CallAsync(lease.ApiToken, "/api/agents/default", endpoint: endpoint);
        }

        await _app.StopAsync(Token);
        await _hub.DisposeAsync();
        Assert.True(stopping.IsCancellationRequested);
        foreach (var url in new[] { new Uri(_http.BaseAddress!, "/api/hub/healthz"), new Uri(endpoint, "/api/healthz") })
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => _http.GetAsync(url, Token));
            Assert.Equal(HttpRequestError.ConnectionError, error.HttpRequestError);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        _deadline.Dispose();
        try
        {
            await _app.DisposeAsync();
            await _hub.DisposeAsync();
        }
        finally
        {
            _root.Delete(recursive: true);
        }
    }
}
