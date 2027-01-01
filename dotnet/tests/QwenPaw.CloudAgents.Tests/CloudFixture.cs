using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.CloudAgents.Tests;

internal sealed class CloudFixture : IDisposable
{
    internal const string Url = "https://agenthub.cn-beijing.aliyuncs.com/agents/blue";
    internal const string Alias = "blue";
    internal const string KeyName = "PAW_HUB_ACCESS";
    internal const string Key = "FAKE-credential_1234567890";
    internal const string Hub = "https://agenthub.cn-beijing.aliyuncs.com/agents?maxResults=10";
    internal const string Other = "https://second.example.org/api";
    internal static readonly CloudAgent Gateway = new(Alias, Url, CloudAuth.Gateway, KeyName);
    internal static readonly ChatSpec Chat = ChatSpec.Create("main");

    internal readonly Handler Public = new();
    internal readonly Handler Private = new();
    internal readonly CloudAgentClient Client;
    internal readonly ConcurrentQueue<string> Reads = new();
    internal readonly ConcurrentQueue<CloudApproval> Approvals = new();
    internal readonly List<CloudProgress> Updates = [];
    internal readonly Clock Time = new();
    internal Func<string, string?> Credential = name => name == KeyName ? Key : null;

    internal CloudFixture(params CloudAgent[] agents)
    {
        Public.Reply = (_, _) => Ready(new
        {
            name = "Fixture", description = "Agent card", version = "1.0", capabilities = new { streaming = true }
        });
        Private.Reply = (_, _) => Ready(Message("hello"));
        Client = new("main", agents.Length == 0 ? [Gateway] : agents, Public, Private, key =>
        {
            Reads.Enqueue(key);
            return Credential(key);
        }, Time);
    }

    internal Task<bool> Approve(CloudApproval approval, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Approvals.Enqueue(approval);
        return Task.FromResult(true);
    }

    internal Task<CloudResult> Invoke(string message = "plan", string alias = Alias, string? context = null,
        ChatSpec? chat = null, CancellationToken token = default) =>
        Client.InvokeAsync(chat ?? Chat, new(alias, message, context), Approve, Updates.Add, token);

    internal static object Message(string text, string? context = null) =>
        new { message = new { role = "ROLE_AGENT", parts = new[] { new { text } }, contextId = context } };

    internal static object Rpc(object result) => new { jsonrpc = "2.0", id = 1, result };
    internal static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    internal static Task<HttpResponseMessage> Ready(object body) => Task.FromResult(Json(body));

    internal static string Data(object item) => "data: " + JsonSerializer.Serialize(item) + "\n\n";

    internal static HttpResponseMessage Events(string raw, int fragment = int.MaxValue) =>
        StreamResponse(new Fragments(Encoding.UTF8.GetBytes(raw), fragment));

    internal static HttpResponseMessage StreamResponse(Stream stream, string type = "text/event-stream")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return response;
    }

    internal static ToolCall Call(string name, object args) => new(Guid.NewGuid().ToString("N"), name,
        args as string ?? JsonSerializer.Serialize(args));

    public void Dispose() => Client.Dispose();

    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    internal sealed record Observed(HttpMethod Method, string Url, string? Authorization, string? Version,
        string? ContentType, string Accept, string? Body);

    internal sealed class Handler : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<Observed> Requests = new();
        internal Func<Observed, CancellationToken, Task<HttpResponseMessage>> Reply = null!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var item = new Observed(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("A2A-Version", out var protocol) ? protocol.Single() : null,
                request.Content?.Headers.ContentType?.MediaType, request.Headers.Accept.ToString(),
                request.Content == null ? null : await request.Content.ReadAsStringAsync(token));
            Requests.Enqueue(item);
            return await Reply(item, token);
        }
    }

    internal sealed class Fragments(byte[] data, int fragment) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, fragment)], token);
    }
}