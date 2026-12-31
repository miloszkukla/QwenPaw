using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers.Tests;

internal static class ProtocolFixture
{
    internal static readonly ToolDefinition Read = new("read_file", "Read a workspace file.",
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");

    internal static readonly ProviderProfile Qwen = new("dashscope", "DashScope", ProviderKind.OpenAI,
        "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", "qwen-plus");

    internal static TurnRequest Turn(ProviderProfile? provider = null) =>
        new(provider ?? Qwen, [new(Role.System, "Be precise."), new(Role.User, "Read notes.")], [Read]);

    internal static HttpResponseMessage Json(string content, int code = 200) =>
        new((HttpStatusCode)code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Sse(params string[] frames) =>
        new() { Content = new StringContent(string.Concat(frames.Select(f => "data: " + f + "\r\n\r\n")), Encoding.UTF8, "text/event-stream") };

    internal static HttpResponseMessage NdJson(string content) =>
        new() { Content = new StringContent(content, Encoding.UTF8, "application/x-ndjson") };

    internal static HttpResponseMessage Answer() => Sse(
        """{"choices":[{"delta":{"content":"All done."},"finish_reason":"stop"}]}""",
        """{"choices":[],"usage":{"prompt_tokens":50,"completion_tokens":12}}""", "[DONE]");

    internal static HttpResponseMessage RequestFile() => Sse(
        """{"choices":[{"delta":{"tool_calls":[{"id":"one","index":0,"function":{"name":"read_file","arguments":"{\"path\":\"one\"}"}}]},"finish_reason":"tool_calls"}]}""",
        "[DONE]");

    internal static Task<ChatMessage> Result(ToolCall call, CancellationToken token) =>
        Task.FromResult(new ChatMessage(Role.Tool, "File result."));

    internal static async Task<List<TurnEvent>> Collect(AgentLoop loop, TurnRequest? request = null,
        ExecuteTool? execute = null, CancellationToken token = default)
    {
        var events = new List<TurnEvent>();
        await foreach (var item in loop.RunAsync(request ?? Turn(), execute ?? Result, token))
            events.Add(item);
        return events;
    }
}

internal sealed record Captured(Uri Uri, string Method, Dictionary<string, string> Headers, JsonElement Body);

internal sealed class ScriptedHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    internal List<Captured> Requests { get; } = [];

    internal ScriptedHandler(params HttpResponseMessage[] responses)
        : this((index, _) => index < responses.Length
            ? Task.FromResult(responses[index])
            : throw new InvalidOperationException($"Unexpected provider request {index + 1}.")) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = request.Content is null
            ? default
            : JsonElement.Parse(await request.Content.ReadAsStringAsync(token));
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        int index;
        lock (Requests)
        {
            index = Requests.Count;
            Requests.Add(new(request.RequestUri!, request.Method.Method, headers, body));
        }
        return await send(index, token);
    }
}
