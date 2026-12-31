using System.IO.Pipelines;
using System.Net;
using System.Text;
using static QwenPaw.Hub.Tests.HubHttpFixture;

namespace QwenPaw.Hub.Tests;

public sealed class HubProxyTests
{
    [Fact]
    public async Task ReplacesCredentialsAndCopiesOnlyExpectedHeadersAndBody()
    {
        string? auth = null, path = null, agent = null, body = null;
        string[] names = [];
        await using var api = new HubHttpFixture(async (request, token) =>
        {
            auth = request.Headers.Authorization?.Parameter;
            path = request.RequestUri?.AbsoluteUri;
            agent = request.Headers.GetValues("X-Agent-Id").Single();
            names = request.Headers.Select(h => h.Key).Order().ToArray();
            body = await request.Content!.ReadAsStringAsync(token);
            var result = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("saved") };
            result.Headers.Add("Set-Cookie", "ignored=1");
            result.Headers.Add("X-Internal-Token", "ignored");
            result.Headers.Location = new Uri("https://outside.invalid");
            result.Headers.Add("X-QwenPaw-Chat-Id", "abc");
            result.Headers.ETag = new("\"updated\"");
            return result;
        });
        var session = api.Hub.Accounts.Login("owner", Password);
        var result = await api.Call("PUT", "/api/workspace/file?filename=a%20b", session.Token, new { text = "demo" },
            ctx =>
            {
                var h = ctx.Request.Headers;
                h.Origin = "http://127.0.0.1:8000";
                h.Cookie = "discard";
                h["X-Forwarded-For"] = "192.0.2.1";
                h["X-Agent-Id"] = "writer";
                h["X-QwenPaw-Runtime-Token"] = "discard";
                h.IfMatch = "\"current\"";
            });
        Assert.Equal(201, result.Response.StatusCode);
        Assert.Equal("saved", Text(result));
        Assert.Equal("abc", result.Response.Headers["X-QwenPaw-Chat-Id"]);
        Assert.Equal("\"updated\"", result.Response.Headers.ETag);
        Assert.Empty(result.Response.Headers.SetCookie.ToString());
        Assert.Empty(result.Response.Headers.Location.ToString());
        Assert.False(result.Response.Headers.ContainsKey("X-Internal-Token"));
        Assert.Equal("http://127.0.0.1:31000/api/workspace/file?filename=a%20b", path);
        Assert.Equal("writer", agent);
        Assert.Equal("""{"text":"demo"}""", body);
        Assert.Equal(["Authorization", "If-Match", "X-Agent-Id"], names);
        using var lease = await api.Hub.Profiles.AcquireAsync(session.User.UserId, TestContext.Current.CancellationToken);
        Assert.Equal(lease.ApiToken, auth);
        Assert.NotEqual(session.Token, auth);
    }

    private sealed class FlushProbe : MemoryStream
    {
        public TaskCompletionSource Flushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (Length > 0) Flushed.TrySetResult();
            return base.FlushAsync(cancellationToken);
        }
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("stop")]
    [InlineData("disconnect")]
    [InlineData("disable")]
    public async Task StreamsFirstEventImmediatelyAndDetachesOnRevocation(string action)
    {
        var pipe = new Pipe();
        var output = new FlushProbe();
        using var disconnect = new CancellationTokenSource();
        var token = TestContext.Current.CancellationToken;
        await using var api = new HubHttpFixture((_, _) =>
        {
            var response = new HttpResponseMessage { Content = new StreamContent(pipe.Reader.AsStream()) };
            response.Content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(response);
        });

        var user = api.Hub.Accounts.CreateUser("member", Password);
        var session = api.Hub.Accounts.Login("member", Password);
        Task stream = api.Call("GET", "/api/runs/42/events", session.Token, configure: ctx =>
        {
            ctx.RequestAborted = disconnect.Token;
            ctx.Response.Body = output;
        });
        try
        {
            await pipe.Writer.WriteAsync("data: first\n\n"u8.ToArray(), token);
            await output.Flushed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal("data: first\n\n", Encoding.UTF8.GetString(output.ToArray()));
            Assert.False(stream.IsCompleted);
            Assert.Equal(1, api.Hub.Profiles.Get(user.UserId).Leases);
            switch (action)
            {
                case "logout":
                    api.Hub.Accounts.Logout(session.Token);
                    break;
                case "stop":
                    await api.Hub.Profiles.StopAsync(user.UserId, token).WaitAsync(TimeSpan.FromSeconds(5), token);
                    break;
                case "disconnect":
                    await disconnect.CancelAsync();
                    break;
                case "disable":
                    var owner = api.Hub.Accounts.Login("owner", Password);
                    var result = await api.Call("PATCH", $"/api/hub/admin/users/{user.UserId}", owner.Token,
                        new { disabled = true }).WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(200, result.Response.StatusCode);
                    break;
            }
            await stream.WaitAsync(TimeSpan.FromSeconds(5), token);
            var profile = api.Hub.Profiles.Get(user.UserId);
            Assert.Equal(0, profile.Leases);
            Assert.Equal(action is "stop" or "disable" ? "stopped" : "running", profile.Status);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await stream;
        }
    }

    [Fact]
    public async Task ChunkedUploadsAreLimitedAndRuntimeFailuresDoNotLeakDetails()
    {
        await using var api = new HubHttpFixture(async (request, token) =>
        {
            if (request.Content != null)
                await request.Content.CopyToAsync(Stream.Null, token);
            throw new HttpRequestException("private runtime failure");
        });
        string token = api.Hub.Accounts.Login("owner", Password).Token;
        var oversized = await api.Call("POST", "/api/console/chat", token, new { }, ctx =>
        {
            ctx.Request.ContentLength = null;
            ctx.Request.Headers.TransferEncoding = "chunked";
            ctx.Request.Body = new MemoryStream(new byte[28 * 1024 * 1024 + 1]);
        });
        Assert.Equal(413, oversized.Response.StatusCode);
        var failed = await api.Call("GET", "/api/chats", token);
        Assert.Equal(502, failed.Response.StatusCode);
        Assert.DoesNotContain("private runtime failure", Text(failed));
    }
}
