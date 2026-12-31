using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace QwenPaw.Hub.Tests;

public sealed class HubInferenceSocketTests : IAsyncLifetime
{
    private const int Reservation = 4096 + 256;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-inference-");
    private readonly CancellationTokenSource _deadline =
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private CancellationToken Token => _deadline.Token;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false
    });
    private readonly ConcurrentQueue<JsonElement> _calls = new();
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication _model;
    private WebApplication _app = null!;
    private PawHub _hub = null!;
    private Uri _origin = null!;
    private volatile bool _pause, _redirect, _credentials;
    private int _unexpected;

    public HubInferenceSocketTests()
    {
        _deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(HubInferenceSocketTests).Assembly.GetName().Name
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _model = builder.Build();
        _model.Run(ServeAsync);
    }

    public async ValueTask InitializeAsync()
    {
        await _model.StartAsync(Token);
        _origin = new Uri(Assert.Single(_model.Urls));
        Assert.Equal("127.0.0.1", _origin.Host);
        _hub = new PawHub(_root.FullName, LocalHubRuntime.WithInference(new Uri(_origin, "/v1"),
            "tiny", contextTokens: 4096, maxTokens: 256));
        _app = _hub.Build(port: 0);
        await _app.StartAsync(Token);
        _http.BaseAddress = new Uri(Assert.Single(_app.Urls));
        Assert.Equal("127.0.0.1", _http.BaseAddress.Host);
    }

    private async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        if (request.Method != "POST" || request.Path != "/v1/chat/completions" ||
            request.QueryString.HasValue || request.Host.Value != _origin.Authority)
        {
            Interlocked.Increment(ref _unexpected);
            response.StatusCode = 404;
            return;
        }
        if (request.Headers.Keys.Any(key => key.ToLowerInvariant() is
            "authorization" or "proxy-authorization" or "cookie" or "x-api-key" or "x-qwenpaw-token"))
            _credentials = true;
        _calls.Enqueue(await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: token));
        if (_redirect)
        {
            response.Redirect("/unexpected", permanent: false, preserveMethod: true);
            return;
        }

        int index = _calls.Count;
        response.ContentType = "text/event-stream";
        Task Frame(object data) => response.WriteAsync("data: " + JsonSerializer.Serialize(data) + "\n\n", token);
        await Frame(new { choices = new[] { new { index = 0, delta = new { content = "Local" } } } });
        await response.Body.FlushAsync(token);
        if (_pause && index == 1)
            await _resume.Task.WaitAsync(token);
        await Frame(new { choices = new[] { new { index = 0, delta = new { content = $" answer-{index}" } } } });
        await Frame(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } } });
        await Frame(new
        {
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = 7, completion_tokens = 3, total_tokens = 10,
                prompt_tokens_details = new { cached_tokens = 2 } }
        });
        await response.WriteAsync("data: [DONE]\n\n", token);
    }

    private HubSession SignIn(string name, bool admin = false)
    {
        string password = Guid.NewGuid().ToString("N");
        if (admin) _hub.Accounts.InitializeAdmin(name, password);
        else _hub.Accounts.CreateUser(name, password);
        return _hub.Accounts.Login(name, password);
    }

    private async Task<HttpResponseMessage> SendAsync(HubSession session, HttpMethod method, string path,
        object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        if (body != null) request.Content = JsonContent.Create(body);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
    }

    private async Task<string> ChatAsync(HubSession session, string prompt, string? expected, bool pause = false)
    {
        _pause = pause;
        using var response = await SendAsync(session, HttpMethod.Post, "/api/console/chat",
            new { session_id = "shared-session", user_id = "shared-user", prompt });
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        string run = Assert.Single(response.Headers.GetValues("X-QwenPaw-Run-Id"));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        JsonElement final = default;
        while (await reader.ReadLineAsync(Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            final = JsonSerializer.Deserialize<JsonElement>(line.AsSpan(6));
            if (pause && final.GetProperty("object").GetString() == "content")
            {
                // The provider cannot finish until the client sees the first delta.
                Assert.Equal("Local", final.GetProperty("text").GetString());
                var summary = _hub.Budgets.Summary(session.User.UserId);
                Assert.Equal(Reservation, summary.Member.Reserved);
                Assert.Equal(Reservation, summary.Organization.Reserved);
                _resume.TrySetResult();
                pause = false;
            }
        }
        Assert.False(pause);
        Assert.Equal("response", final.GetProperty("object").GetString());
        Assert.Equal(run, final.GetProperty("id").GetString());
        Assert.Equal(expected == null ? "failed" : "completed", final.GetProperty("status").GetString());
        if (expected != null)
        {
            var message = Assert.Single(final.GetProperty("output").EnumerateArray());
            var content = Assert.Single(message.GetProperty("content").EnumerateArray());
            Assert.Equal(expected, content.GetProperty("text").GetString());
        }
        return run;
    }

    [Fact]
    public async Task SharedClientIdsKeepHistoriesPrivateAndSettleReportedUsagePerMember()
    {
        var east = SignIn("east", admin: true);
        var west = SignIn("west");
        using var left = await _hub.Profiles.AcquireAsync(east.User.UserId, Token);
        using var right = await _hub.Profiles.AcquireAsync(west.User.UserId, Token);
        Assert.NotEqual(left.Endpoint, right.Endpoint);
        Assert.NotEqual(left.ApiToken, right.ApiToken);
        _hub.Budgets.SetLimit(east.User.UserId, Reservation + 10);
        string run = await ChatAsync(east, "east private", "Local answer-1", pause: true);
        using var inaccessible = await SendAsync(west, HttpMethod.Get, $"/api/runs/{run}");
        Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);
        await ChatAsync(west, "west private", "Local answer-2");
        await ChatAsync(east, "follow up", "Local answer-3");

        var calls = _calls.ToArray();
        Assert.False(_credentials);
        Assert.Equal(0, _unexpected);
        foreach (var call in calls)
        {
            Assert.Equal("tiny", call.GetProperty("model").GetString());
            Assert.Equal(256, call.GetProperty("max_tokens").GetInt32());
            Assert.Equal(1, call.GetProperty("n").GetInt32());
            Assert.True(call.GetProperty("stream").GetBoolean());
            Assert.True(call.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
            Assert.False(call.TryGetProperty("tools", out _));
            foreach (var secret in new[] { left.ApiToken, right.ApiToken, east.Token, west.Token })
                Assert.False(call.GetRawText().Contains(secret, StringComparison.Ordinal), "Credentials in model request.");
        }
        static string History(JsonElement call) => call.GetProperty("messages").GetRawText();
        Assert.Collection(calls,
            first => Assert.Contains("east private", History(first)),
            second =>
            {
                Assert.Contains("west private", History(second));
                Assert.DoesNotContain("east private", History(second));
                Assert.DoesNotContain("Local answer-1", History(second));
            },
            third =>
            {
                Assert.Contains("east private", History(third));
                Assert.Contains("Local answer-1", History(third));
                Assert.Contains("follow up", History(third));
                Assert.DoesNotContain("west private", History(third));
                Assert.DoesNotContain("Local answer-2", History(third));
            });

        var summary = _hub.Budgets.Summary(east.User.UserId);
        Assert.Equal(20, summary.Member.Charged);
        Assert.Equal(10, _hub.Budgets.Summary(west.User.UserId).Member.Charged);
        Assert.Equal(30, summary.Organization.Actual);
        Assert.Equal(0, summary.Organization.Reserved);
        var model = Assert.Single(_hub.Budgets.Report().Models);
        Assert.Equal("tiny", model.Model);
        Assert.Equal(21, model.InputTokens);
        Assert.Equal(9, model.OutputTokens);
        Assert.Equal(6, model.CachedTokens);

        // Only 4,342 tokens remain. Reject the turn before sending another prompt.
        await ChatAsync(east, "over budget", expected: null);
        Assert.Equal(calls, _calls.ToArray());
        Assert.Equal(20, _hub.Budgets.Summary(east.User.UserId).Member.Charged);
    }

    [Fact]
    public async Task MemberCannotChangeModelOrEnableToolsShellOrWorkspace()
    {
        _hub.Accounts.InitializeAdmin("owner", Guid.NewGuid().ToString("N"));
        var member = SignIn("member");
        using var models = await SendAsync(member, HttpMethod.Get, "/api/models");
        models.EnsureSuccessStatusCode();
        var list = await models.Content.ReadFromJsonAsync<JsonElement>(Token);
        var model = Assert.Single(list.EnumerateArray());
        Assert.Equal("tiny", model.GetProperty("model").GetString());

        async Task Denied(HttpMethod method, string path, object? body = null)
        {
            using var response = await SendAsync(member, method, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        await Denied(HttpMethod.Put, "/api/models/active", new { provider_id = model.GetProperty("id"),
            model = "other", base_url = new Uri(_origin, "/other") });
        await Denied(HttpMethod.Put, "/api/agents/default", new { shell_enabled = true, tools_enabled = true });
        await Denied(HttpMethod.Get, "/api/workspace/tree");
        await Denied(HttpMethod.Put, "/api/workspace/file-content?path=note.md", new { content = "test" });
        await Denied(HttpMethod.Get, "/api/tools");
        await Denied(HttpMethod.Get, "/api/agents/default/tools");
        await ChatAsync(member, "ordinary prompt", "Local answer-1");
        Assert.Equal("tiny", Assert.Single(_calls).GetProperty("model").GetString());
        Assert.Equal(0, _unexpected);
    }

    [Fact]
    public async Task ModelRedirectFailsWithoutForwardingPromptAndClosesReservation()
    {
        var owner = SignIn("owner", admin: true);
        _redirect = true;
        await ChatAsync(owner, "private prompt", expected: null);
        Assert.Single(_calls);
        Assert.Equal(0, _unexpected);
        var usage = _hub.Budgets.Summary(owner.User.UserId).Member;
        Assert.Equal(0, usage.Reserved);
        Assert.Equal(Reservation, usage.Conservative);
    }

    public async ValueTask DisposeAsync()
    {
        _resume.TrySetResult();
        _http.Dispose();
        try
        {
            if (_app != null) await _app.DisposeAsync();
            if (_hub != null) await _hub.DisposeAsync();
            await _model.DisposeAsync();
        }
        finally
        {
            _deadline.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
