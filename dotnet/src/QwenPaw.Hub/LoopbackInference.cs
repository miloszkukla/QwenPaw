using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Hub;

/// <summary>A single text completion per admission, with no tool execution, retry or model discovery.</summary>
internal sealed class LoopbackInference(LoopbackModel model, HttpMessageHandler? transport = null) : IAgentLoop, IDisposable
{
    private readonly HttpClient _client = new(transport ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.Zero
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([model.Model]);
    }

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromMinutes(10));
        var token = lifetime.Token;
        using var outbound = new HttpRequestMessage(HttpMethod.Post, model.Completions)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = JsonContent.Create(new
            {
                model = model.Model,
                messages = request.History.Select(m => new { role = m.Role.ToString().ToLowerInvariant(), content = m.Text }),
                stream = true,
                stream_options = new { include_usage = true },
                max_tokens = model.Output,
                n = 1
            })
        };
        outbound.Headers.Accept.ParseAdd("text/event-stream, application/json");
        // Use a known Content-Length for local servers without chunked request support.
        await outbound.Content.LoadIntoBufferAsync(64 * 1024 * 1024, token);
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
        headers.CancelAfter(TimeSpan.FromMinutes(5));
        using var response = await _client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, headers.Token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HubException(502, "local_inference_rejected");

        var reading = new Completion();
        await using var body = await response.Content.ReadAsStreamAsync(token);
        using var stream = new BoundedResponse(body);
        string? type = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(type, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            bool done = false;
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(token))
            {
                if (item.EventType == "error") throw Invalid();
                if (item.Data.Trim() == "[DONE]")
                {
                    done = true;
                    break;
                }
                if (reading.Read(item.Data, streaming: true) is { Length: > 0 } delta)
                    yield return new(TurnEventKind.Text, Text: delta);
            }
            if (!done) throw Invalid();
        }
        else if (string.Equals(type, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            reading.Read(await reader.ReadToEndAsync(token), streaming: false);
        }
        else throw Invalid();

        if (!reading.Finished || reading.Text.Length == 0) throw Invalid();
        // Usage is cumulative in the wire protocol. Publish it only once, before the final message.
        if (reading.Usage is { } usage)
        {
            yield return new(TurnEventKind.Usage, Usage: usage);
            if (usage.InputTokens > model.Context || usage.OutputTokens > model.Output)
                throw new HubException(502, "local_inference_limit_exceeded");
        }
        yield return new(TurnEventKind.Message, Message: new ChatMessage(Role.Assistant, reading.Text.ToString()));
    }

    private static HubException Invalid() => new(502, "invalid_local_completion");

    private sealed class Completion
    {
        internal readonly StringBuilder Text = new();
        internal bool Finished;
        internal TokenUsage? Usage;

        internal string? Read(string data, bool streaming)
        {
            try
            {
                using var document = JsonDocument.Parse(data);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                    !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                    throw Invalid();
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null)
                {
                    if (Usage != null || usage.ValueKind != JsonValueKind.Object) throw Invalid();
                    int input = Count(usage, "prompt_tokens"), output = Count(usage, "completion_tokens");
                    int cached = usage.TryGetProperty("prompt_tokens_details", out var details) &&
                        details.ValueKind == JsonValueKind.Object && details.TryGetProperty("cached_tokens", out _)
                        ? Count(details, "cached_tokens") : 0;
                    if (cached > input || input == 0 || output == 0 ||
                        usage.TryGetProperty("total_tokens", out _) && Count(usage, "total_tokens") != (long)input + output)
                        throw Invalid();
                    Usage = new(input, output, cached);
                }
                if (choices.GetArrayLength() == 0 && Finished && Usage != null) return null;
                if (Finished || choices.GetArrayLength() != 1) throw Invalid();
                var choice = choices[0];
                if (choice.TryGetProperty("index", out _) && Count(choice, "index") != 0) throw Invalid();
                var message = choice.GetProperty(streaming ? "delta" : "message");
                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind != JsonValueKind.Null ||
                    message.TryGetProperty("function_call", out var call) && call.ValueKind != JsonValueKind.Null)
                    throw Invalid();
                string? delta = message.TryGetProperty("content", out var content) ? content.GetString() : null;
                if (Text.Length + (delta?.Length ?? 0) > 1024 * 1024) throw Invalid();
                Text.Append(delta);
                if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind != JsonValueKind.Null)
                {
                    if (finish.GetString() is not ("stop" or "length")) throw Invalid();
                    Finished = true;
                }
                if (Usage != null && !Finished) throw Invalid();
                return delta;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                throw Invalid();
            }
        }

        private static int Count(JsonElement value, string name) =>
            value.GetProperty(name).TryGetInt32(out int n) && n >= 0 ? n : throw Invalid();
    }

    private sealed class BoundedResponse(Stream inner) : Stream
    {
        private int _remaining = 16 * 1024 * 1024;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromMinutes(2));
            int read = await inner.ReadAsync(buffer, idle.Token);
            if ((_remaining -= read) < 0) throw Invalid();
            return read;
        }
    }

    public void Dispose() => _client.Dispose();
}
