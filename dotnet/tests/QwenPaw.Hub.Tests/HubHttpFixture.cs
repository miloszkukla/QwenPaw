using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace QwenPaw.Hub.Tests;

/// <summary>Exercise the actual route table, JSON binding and middleware without opening a socket.</summary>
internal sealed class HubHttpFixture : IAsyncDisposable
{
    internal const string Password = "an offline test passphrase";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-http-");
    private readonly WebApplication _app;
    private readonly RequestDelegate _handle;
    internal readonly PawHub Hub;

    internal HubHttpFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null,
        HubLauncher? launch = null)
    {
        Hub = new(_root.FullName, launch ?? Start, 5, null, new Transport(send));
        Hub.Accounts.InitializeAdmin("owner", Password);
        _app = Hub.Build(port: 0);
        _handle = Pipeline(_app);
    }

    private static Task<HubRuntime> Start(HubLaunch launch, CancellationToken token) =>
        Task.FromResult(new HubRuntime(new Uri("http://127.0.0.1:31000"), new EmptyRuntime()));

    private sealed class EmptyRuntime : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send == null ? throw new InvalidOperationException("Unexpected API call.") : send(request, token);
    }

    internal static RequestDelegate Pipeline(WebApplication app)
    {
        app.UseEndpoints(static _ => { });
        return ((IApplicationBuilder)app).Build();
    }

    private sealed record BodyFeature(bool CanHaveBody) : IHttpRequestBodyDetectionFeature;

    internal static DefaultHttpContext Context(WebApplication app, int port, string method, string target,
        string? bearer = null, byte[]? body = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = app.Services };
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Connection.LocalPort = port;
        ctx.Request.Host = new HostString("127.0.0.1", port);
        ctx.Request.Scheme = "http";
        ctx.Request.Method = method;
        var path = target.Split('?', 2);
        ctx.Request.Path = path[0];
        if (path.Length == 2) ctx.Request.QueryString = new QueryString("?" + path[1]);
        if (bearer != null) ctx.Request.Headers.Authorization = "Bearer " + bearer;
        ctx.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyFeature(body != null));
        if (body != null)
        {
            ctx.Request.Body = new MemoryStream(body);
            ctx.Request.ContentLength = body.Length;
            ctx.Request.ContentType = "application/json";
        }
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    internal async Task<DefaultHttpContext> Call(string method, string target, string? bearer = null, object? body = null,
        Action<DefaultHttpContext>? configure = null)
    {
        var ctx = Context(_app, 8000, method, target, bearer, body == null ? null : JsonSerializer.SerializeToUtf8Bytes(body));
        configure?.Invoke(ctx);
        await _handle(ctx);
        return ctx;
    }

    internal static string Text(HttpContext ctx) => Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

    internal static JsonElement Json(HttpContext ctx) => JsonSerializer.Deserialize<JsonElement>(Text(ctx));

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await Hub.DisposeAsync();
        _root.Delete(recursive: true);
    }
}
