using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.RemoteMemory.Tests;

internal sealed record Request(HttpMethod Method, string Path, JsonElement Body, string? Authorization, string? TenantKey);

internal sealed class Trial : IDisposable
{
    internal const string ApiKey = "synthetic-only-key";
    internal const string Chat = "private-chat-identifier";
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static RemoteMemoryOptions Adbpg => new(RemoteMemoryBackend.Adbpg, "https://adbpg.invalid/prefix/");
    internal static RemoteMemoryOptions Viking => new(RemoteMemoryBackend.OpenViking, "https://viking.invalid/prefix");
    internal static ChatMessage[] Turn =>
    [
        new(Role.User, "goal") { Id = "user-id" },
        new(Role.Assistant, "⟦private⟧\nvisible answer", Reasoning: "hidden reasoning") { Id = "assistant-id" }
    ];

    internal string Root { get; } = Directory.CreateTempSubdirectory("qp-remotememory-").FullName;
    internal ConcurrentQueue<Request> Requests { get; } = new();
    internal ConcurrentQueue<double> Delays { get; } = new();
    internal Func<Request, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (request, _) => Task.FromResult(Default(request));

    internal static HttpResponseMessage Default(Request call) => call.Path switch
    {
        "/prefix/health" => Health(),
        "/prefix/api/v1/search/search" when call.Body.GetProperty("mode").GetString() == "context" =>
            Ok(new { digest = "remote decision" }),
        "/prefix/api/v1/search/search" => Ok(new
        {
            memories = new[] { new { uri = "viking://~/memories/1", score = .8, @abstract = "listed memory" } }
        }),
        "/prefix/v3/memories/search/" => Json("""{"results":[{"score":0.8,"content":"remote decision"}]}"""),
        "/prefix/v3/memories/add/" => new HttpResponseMessage(HttpStatusCode.Accepted),
        _ => Ok(new { })
    };

    internal static HttpResponseMessage Health(string account = "account", string user = "user") =>
        Json(JsonSerializer.Serialize(new { auth_mode = "api_key", account_id = account, user_id = user }));

    internal static HttpResponseMessage Ok(object result) =>
        Json(JsonSerializer.Serialize(new { status = "ok", result }));

    internal static HttpResponseMessage Json(string content, int code = 200) =>
        new((HttpStatusCode)code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    internal RemoteMemoryService Connect(RemoteMemoryOptions options, string agent = "worker", string chat = Chat,
        string key = ApiKey, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(Root, agent, chat, options, key, new Handler(this), delay ?? ((interval, token) =>
        {
            token.ThrowIfCancellationRequested();
            Delays.Enqueue(interval.TotalSeconds);
            return Task.CompletedTask;
        }));

    private sealed class Handler(Trial trial) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? default :
                JsonElement.Parse(await request.Content.ReadAsStringAsync(token));
            var item = new Request(request.Method, request.RequestUri!.PathAndQuery, body,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-API-Key", out var keys) ? keys.Single() : null);
            trial.Requests.Enqueue(item);
            return await trial.Respond(item, token);
        }
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
