using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QwenPaw.HubClient.Tests;

public sealed class HubConnectionTests
{
    private const string Origin = "http://127.0.0.1:8123";
    private const string Password = "fixture-password";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Token = new('A', 64);
    private static readonly string UserId = new('a', 32);

    private sealed record Captured(HttpMethod Method, Uri Uri, string? Authorization, string? Accept, string? Body);

    private sealed class Handler(Func<Captured, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        internal List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var sent = new Captured(message.Method, message.RequestUri!, message.Headers.Authorization?.ToString(),
                message.Headers.Accept.Single().MediaType,
                message.Content == null ? null : await message.Content.ReadAsStringAsync(ct));
            Requests.Add(sent);
            var result = await reply(sent, ct);
            result.RequestMessage = message;
            return result;
        }
    }

    private static Handler Replies(Func<Captured, HttpResponseMessage> reply) =>
        new((request, _) => Task.FromResult(reply(request)));

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static object User(string name = "alice", string? id = null, bool disabled = false) =>
        new { user_id = id ?? UserId, username = name, disabled, is_admin = true, extra = 42 };

    private static HttpResponseMessage Login(string name = "alice", string? token = null, string? id = null,
        string scope = "all", bool disabled = false, int days = 1) =>
        Json(new { user = User(name, id, disabled), token = token ?? Token, scope, expires_at = DateTimeOffset.UtcNow.AddDays(days) });

    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:00080")]
    [InlineData("http://127.0.0.1:0")]
    [InlineData("http://127.0.0.1:65536")]
    [InlineData("http://127.0.0.1:8000?query")]
    [InlineData("http://127.0.0.1:8000/api")]
    [InlineData("http://127.0.0.1:8000/a/..")]
    [InlineData("http://127.0.0.1:8000#fragment")]
    [InlineData("http://127.0.0.1:8000\\")]
    [InlineData("http://127.0.0.1:8000\n")]
    [InlineData("https://127.0.0.1:8000")]
    [InlineData("http://127.1:8000")]
    [InlineData("http://2130706433:8000")]
    [InlineData("http://0x7f000001:8000")]
    [InlineData("http://127.0.0.2:8000")]
    [InlineData("http://localhost:8000")]
    [InlineData("http://[::1]:8000")]
    [InlineData("http://account:fixture-password@127.0.0.1:8000")]
    public void ChecksLiteralEndpointBeforeUriNormalization(string address)
    {
        using var handler = Replies(_ => Login());
        var error = Assert.Throws<HubClientException>(() => new HubConnection(address, handler));
        Assert.DoesNotContain(Password, error.ToString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvitedRegistrationCreatesNoSessionAndLoginCanOnlySucceedOnce()
    {
        var invite = new string('C', 64);
        var handler = Replies(req => req.Uri.AbsolutePath == "/api/auth/register"
            ? Json(User(), HttpStatusCode.Created) : Login());
        using var connection = new HubConnection(Origin + "/", handler);
        await connection.RegisterAsync("alice", Password, invite, Ct);
        Assert.Throws<HubClientException>(() => connection.Identity);
        var signup = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, signup.Method);
        Assert.Equal(Origin + "/api/auth/register", signup.Uri.AbsoluteUri);
        Assert.Null(signup.Authorization);
        var body = JsonElement.Parse(signup.Body!);
        Assert.Equal(invite, body.GetProperty("invite_code").GetString());
        Assert.Equal("alice", body.GetProperty("username").GetString());
        Assert.Equal(Password, body.GetProperty("password").GetString());
        Assert.Equal(3, body.EnumerateObject().Count());

        await connection.LoginAsync("Alice", Password, Ct);
        var login = handler.Requests[1];
        Assert.Null(login.Authorization);
        Assert.Equal("all", JsonElement.Parse(login.Body!).GetProperty("scope").GetString());
        Assert.Equal("alice", connection.Identity.Username);
        Assert.True(connection.Identity.IsAdmin);
        Assert.Equal(UserId, connection.Identity.UserId);
        Assert.DoesNotContain(Token, connection.Identity.ToString());
        await Assert.ThrowsAsync<HubClientException>(() => connection.LoginAsync("bob", Password, Ct));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("identity")]
    [InlineData("username")]
    [InlineData("expired")]
    [InlineData("disabled")]
    [InlineData("scope")]
    public async Task RejectsInvalidSessionGrants(string fault)
    {
        var handler = Replies(_ => Login(name: fault == "username" ? "bob" : "alice",
            token: fault == "token" ? new string('A', 63) + "\n" : null,
            id: fault == "identity" ? "bad-id" : null, scope: fault == "scope" ? "control" : "all",
            disabled: fault == "disabled", days: fault == "expired" ? -1 : 1));
        using var connection = new HubConnection(Origin, handler);
        var error = await Assert.ThrowsAsync<HubClientException>(() => connection.LoginAsync("alice", Password, Ct));
        Assert.DoesNotContain(Token, error.ToString());
        Assert.Throws<HubClientException>(() => connection.Identity);
    }

    private sealed record Summary(int TotalUsage);

    [Fact]
    public async Task SeparateConnectionsKeepTheirOwnBearersAndSerializeTypedRequests()
    {
        var other = new string('B', 64);
        var a = Replies(r => r.Uri.AbsolutePath == "/api/auth/login" ? Login() :
            Json(new { total_usage = 18, extra = 22 }));
        var b = Replies(r => r.Uri.AbsolutePath == "/api/auth/login" ? Login("bob", other, new string('b', 32)) :
            new(HttpStatusCode.NoContent));
        using var first = new HubConnection(Origin, a);
        using var second = new HubConnection(Origin, b);
        await Task.WhenAll(first.LoginAsync("alice", Password, Ct), second.LoginAsync("bob", Password, Ct));
        const string path = "/api/chats/project%3Ax/messages?agent_id=a%2Fb&before=one%26two&limit=50";
        Assert.Equal(18, (await first.GetAsync<Summary>(path, Ct)).TotalUsage);
        await second.PostAsync("/api/hub/me/password", new { NewPassword = "another-fixture" }, Ct);
        var data = await first.PostAsync<JsonElement>("/api/runs/abc/cancel", null, Ct);
        Assert.Equal(18, data.GetProperty("total_usage").GetInt32());
        await second.LogoutAsync(Ct);
        Assert.Equal(Origin + path, a.Requests[1].Uri.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, a.Requests[1].Method);
        Assert.Equal("application/json", a.Requests[1].Accept);
        Assert.Equal("another-fixture", JsonElement.Parse(b.Requests[1].Body!).GetProperty("new_password").GetString());
        Assert.Equal("/api/auth/logout", b.Requests[2].Uri.AbsolutePath);
        Assert.All(a.Requests.Skip(1), sent => Assert.Equal("Bearer " + Token, sent.Authorization));
        Assert.All(b.Requests.Skip(1), sent => Assert.Equal("Bearer " + other, sent.Authorization));
        Assert.False(first.Lifetime.IsCancellationRequested);
        Assert.True(second.Lifetime.IsCancellationRequested);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8124/api/agents")]
    [InlineData("//127.0.0.1:8124/api/agents")]
    [InlineData("/api/../login")]
    [InlineData("/api//agents")]
    [InlineData("/api/agents/./secret")]
    [InlineData("/api/agents/%2e%2E/secret")]
    [InlineData("/api/%252e%252e/secret")]
    [InlineData("/api/agents/%2Fsecret")]
    [InlineData("/api/agents/%5csecret")]
    [InlineData("/api/agents\\secret")]
    [InlineData("/api/auth/login")]
    [InlineData("/api/agents#ignored")]
    [InlineData("/api/agents?agent_id=%0d%0a")]
    public async Task RejectsUnsafePathsBeforeSendingABearer(string path)
    {
        var handler = Replies(_ => Login());
        using var connection = new HubConnection(Origin, handler);
        await connection.LoginAsync("alice", Password, Ct);
        await Assert.ThrowsAsync<HubClientException>(() => connection.GetAsync<JsonElement>(path, Ct));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnauthorizedEndsOnlyTheSignedInSessionAndCancelsOtherRequests()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (req, token) =>
        {
            if (req.Uri.AbsolutePath == "/api/auth/login") return Login();
            if (req.Uri.AbsolutePath == "/api/wait")
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Json(new { detail = Password }, req.Uri.AbsolutePath == "/api/admin"
                ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized);
        });
        using var connection = new HubConnection(Origin, handler);
        int expired = 0;
        connection.Expired += () => expired++;
        await connection.LoginAsync("alice", Password, Ct);
        var denied = await Assert.ThrowsAsync<HubClientException>(() => connection.GetAsync<JsonElement>("/api/admin", Ct));
        Assert.DoesNotContain(Password, denied.ToString());
        Assert.Equal(0, expired);
        var waiting = connection.GetAsync<JsonElement>("/api/wait", Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await Assert.ThrowsAsync<HubClientException>(() => connection.GetAsync<JsonElement>("/api/agents", Ct));
        await Assert.ThrowsAsync<HubClientException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.True(connection.Lifetime.IsCancellationRequested);
        Assert.Throws<HubClientException>(() => connection.Identity);
        Assert.Equal(1, expired);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task RefusesFailedLoginWithoutEchoingTheServerOrFollowingRedirects(HttpStatusCode status)
    {
        var handler = Replies(_ =>
        {
            var response = Json(new { detail = Password }, status);
            response.Headers.Location = new Uri("http://127.0.0.1:8999/untrusted");
            response.ReasonPhrase = Password;
            return response;
        });
        using var connection = new HubConnection(Origin, handler);
        int expired = 0;
        connection.Expired += () => expired++;
        var error = await Assert.ThrowsAsync<HubClientException>(() => connection.LoginAsync("alice", Password, Ct));
        Assert.DoesNotContain(Password, error.ToString());
        Assert.Single(handler.Requests);
        Assert.Equal(0, expired);
    }

    [Fact]
    public async Task UnreachableLogoutStillDropsLocalCredentials()
    {
        var handler = Replies(req => req.Uri.AbsolutePath == "/api/auth/login"
            ? Login() : throw new HttpRequestException(Password));
        using var connection = new HubConnection(Origin, handler);
        await connection.LoginAsync("alice", Password, Ct);
        var error = await Assert.ThrowsAsync<HubClientException>(() => connection.LogoutAsync(Ct));
        Assert.DoesNotContain(Password, error.ToString());
        Assert.True(connection.Lifetime.IsCancellationRequested);
        Assert.Throws<HubClientException>(() => connection.Identity);
        await connection.LogoutAsync(Ct);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task DoesNotReinstallAReplacedOrCancelledLogin()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler((_, _) => pending.Task);
        using var connection = new HubConnection(Origin, handler);
        var login = connection.LoginAsync("alice", Password, Ct);
        await Assert.ThrowsAsync<HubClientException>(() => connection.LoginAsync("bob", Password, Ct));
        await connection.LogoutAsync(Ct);
        pending.SetResult(Login());
        await Assert.ThrowsAsync<HubClientException>(() => login);
        Assert.Throws<HubClientException>(() => connection.Identity);
    }

    [Fact]
    public async Task RequestAndResponseSizeLimitsApplyBeforeDeserialization()
    {
        var handler = Replies(r => r.Uri.AbsolutePath == "/api/auth/login" ? Login() :
            new HttpResponseMessage { Content = new StreamContent(new MemoryStream(new byte[8 * 1024 * 1024 + 1]))
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } } });
        using var connection = new HubConnection(Origin, handler);
        await Assert.ThrowsAsync<HubClientException>(() => connection.LoginAsync("alice", new string('x', 16 * 1024), Ct));
        Assert.Empty(handler.Requests);
        await connection.LoginAsync("alice", Password, Ct);
        await Assert.ThrowsAsync<HubClientException>(() =>
            connection.PostAsync("/api/console/chat", new { content = new string('x', 1024 * 1024) }, Ct));
        Assert.Single(handler.Requests);
        await Assert.ThrowsAsync<HubClientException>(() => connection.GetAsync<JsonElement>("/api/chats", Ct));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectsDuplicateJsonKeysAndUnexpectedStreamContentTypes()
    {
        var handler = Replies(r => r.Uri.AbsolutePath == "/api/auth/login" ? Login() :
            new HttpResponseMessage { Content = new StringContent("""{"a":1,"a":2}""", Encoding.UTF8, "application/json") });
        using var connection = new HubConnection(Origin, handler);
        await connection.LoginAsync("alice", Password, Ct);
        await Assert.ThrowsAsync<HubClientException>(() => connection.GetAsync<JsonElement>("/api/chats", Ct));
        await Assert.ThrowsAsync<HubClientException>(() => connection.StreamAsync("/api/console/chat", new { }, Ct));
    }

    [Fact]
    public async Task CallerCancellationStopsTheRequestAndLeavesTheAccountSignedIn()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (request, token) =>
        {
            if (request.Uri.AbsolutePath == "/api/auth/login") return Login();
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(new { });
        });
        using var connection = new HubConnection(Origin, handler);
        await connection.LoginAsync("alice", Password, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = connection.GetAsync<JsonElement>("/api/chats", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Equal("alice", connection.Identity.Username);
        Assert.False(connection.Lifetime.IsCancellationRequested);
    }

    private sealed class EventStream : HttpContent
    {
        internal bool Buffered { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Buffered = true;
            throw new InvalidOperationException();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task ReturnsStreamHeadersWithoutReadingTheBodyOrExposingAuthorization()
    {
        var content = new EventStream();
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream") { CharSet = "utf-8" };
        var handler = Replies(r =>
        {
            if (r.Uri.AbsolutePath == "/api/auth/login") return Login();
            var response = new HttpResponseMessage { Content = content };
            response.Headers.Add("X-QwenPaw-Run-Id", "run-id");
            return response;
        });
        using var connection = new HubConnection(Origin, handler);
        await connection.LoginAsync("alice", Password, Ct);
        using var stream = await connection.StreamAsync("/api/console/chat?agent_id=default", new { prompt = "test" }, Ct);
        Assert.Equal("text/event-stream", handler.Requests[1].Accept);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Null(stream.RequestMessage);
        Assert.Equal("run-id", Assert.Single(stream.Headers.GetValues("X-QwenPaw-Run-Id")));
        Assert.False(content.Buffered);
    }
}
