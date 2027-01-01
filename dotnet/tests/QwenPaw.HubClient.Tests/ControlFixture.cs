using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using QwenPaw.Hub;

namespace QwenPaw.HubClient.Tests;

/// <summary>Exercise the actual Hub's routes without a listener or a member API process.</summary>
internal sealed class ControlFixture : IAsyncDisposable
{
    internal const string Passphrase = "offline window fixture";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-window-");
    private readonly WebApplication _app;
    private readonly RequestDelegate _handle;
    internal readonly PawHub Hub;

    internal ControlFixture()
    {
        Hub = new(_root.FullName, (_, _) =>
            Task.FromResult(new HubRuntime(new Uri("http://127.0.0.1:31000"), new EmptyRuntime())));
        Hub.Accounts.InitializeAdmin("owner", Passphrase);
        _app = Hub.Build(port: 0);
        _app.UseEndpoints(static _ => { });
        _handle = ((IApplicationBuilder)_app).Build();
    }

    private sealed class EmptyRuntime : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record BodyFeature(bool CanHaveBody) : IHttpRequestBodyDetectionFeature;
    internal HttpMessageHandler Client() => new Transport(this, null);
    internal HttpMessageHandler Client(Func<HubUser, MemberApi> route) => new Transport(this, route);

    private sealed class Transport(ControlFixture fixture, Func<HubUser, MemberApi>? route) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            bool control = uri.AbsolutePath.StartsWith("/api/auth/", StringComparison.Ordinal) ||
                uri.AbsolutePath.StartsWith("/api/hub/", StringComparison.Ordinal);
            var auth = request.Headers.Authorization;
            using var lease = control ? null : fixture.Hub.Accounts.Require(auth!.Parameter!, HubScope.All);
            var member = lease == null ? null : (route ?? throw new InvalidOperationException())(lease.User);
            var context = new DefaultHttpContext
            {
                RequestServices = member?.Services ?? fixture._app.Services,
                RequestAborted = token
            };
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Connection.LocalPort = uri.Port;
            context.Request.Host = new HostString("127.0.0.1", uri.Port);
            context.Request.Scheme = "http";
            context.Request.Method = request.Method.Method;
            context.Request.Path = uri.AbsolutePath;
            context.Request.QueryString = new QueryString(uri.Query);
            if (auth != null)
                context.Request.Headers.Authorization = member?.Authorization ?? auth.ToString();
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyFeature(request.Content != null));
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsByteArrayAsync(token);
                context.Request.Body = new MemoryStream(body);
                context.Request.ContentLength = body.Length;
                context.Request.ContentType = "application/json";
            }
            using var output = new MemoryStream();
            context.Response.Body = output;
            await (member?.Handle ?? fixture._handle)(context);
            var result = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode)
            {
                Content = new ByteArrayContent(output.ToArray())
            };
            if (context.Response.ContentType != null)
                result.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(context.Response.ContentType);
            foreach (string key in new[] { "X-QwenPaw-Chat-Id", "X-QwenPaw-Run-Id" })
                if (context.Response.Headers.TryGetValue(key, out var value)) result.Headers.Add(key, value.ToString());
            await context.Response.CompleteAsync();
            return result;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await Hub.DisposeAsync();
        _root.Delete(true);
    }
}

public sealed class NativeControlTests
{
    [Fact]
    public async Task ActualHubRegistrationAndScopedRuntimeManagementAcceptClientMessages()
    {
        var token = TestContext.Current.CancellationToken;
        await using var test = new ControlFixture();
        using var owner = new HubConnection("http://127.0.0.1:8000", test.Client());
        await owner.LoginAsync("owner", ControlFixture.Passphrase, token);
        Assert.True(owner.Identity.IsAdmin);
        var batch = await owner.PostAsync<JsonElement>("/api/hub/admin/invite-batches",
            new { count = 1, lifetime_hours = 12 }, token);
        string code = batch[0].GetProperty("code").GetString()!;
        using var member = new HubConnection("http://127.0.0.1:8000", test.Client());
        await member.RegisterAsync("member", ControlFixture.Passphrase, code, token);
        await member.LoginAsync("member", ControlFixture.Passphrase, token);
        Assert.False(member.Identity.IsAdmin);
        var id = member.Identity.UserId;
        Assert.NotEqual(owner.Identity.UserId, id);
        await Assert.ThrowsAsync<HubClientException>(() => member.GetAsync<JsonElement>("/api/hub/admin/users", token));
        var usage = await member.GetAsync<JsonElement>("/api/hub/me/usage", token);
        Assert.Equal(id, usage.GetProperty("member").GetProperty("subject").GetString());
        var started = await member.PostAsync<JsonElement>("/api/hub/me/runtime/start", null, token);
        Assert.Equal(id, started.GetProperty("user_id").GetString());
        var stopped = await owner.PostAsync<JsonElement>("/api/hub/admin/users/" + id + "/runtime/stop", null, token);
        Assert.Equal("stopped", stopped.GetProperty("status").GetString());
        bool expired = false;
        member.Expired += () => expired = true;
        test.Hub.Accounts.RevokeSessions(id);
        await Assert.ThrowsAsync<HubClientException>(() => member.GetAsync<JsonElement>("/api/hub/me", token));
        Assert.True(expired);
        await owner.LogoutAsync(token);
    }
}
