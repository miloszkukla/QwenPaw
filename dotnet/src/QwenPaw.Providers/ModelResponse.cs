using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

/// <summary>One isolated accumulator per attempt, discarded on any transport or protocol failure.</summary>
internal sealed partial class ModelResponse(ProviderKind protocol, bool budgetedReasoning)
{
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly SortedDictionary<int, PendingCall> _calls = [];
    private readonly SortedDictionary<int, JsonElement> _replay = [];
    private readonly Queue<TurnEvent> _deltas = [];
    private bool _finished;
    private bool _terminal;
    private ProviderException? _finishError;

    internal TokenUsage? Usage { get; private set; }
    internal bool Started => _text.Length != 0 || _reasoning.Length != 0 || _calls.Count != 0;
    internal JsonElement[] ReplayItems => _replay.Values.ToArray();

    internal async IAsyncEnumerable<TurnEvent> StreamAsync(HttpClient client, Endpoint endpoint, string body,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var idleLimit = TimeSpan.FromMinutes(2);
        timeout.CancelAfter(endpoint.HeaderTimeout);
        using var response = await endpoint.SendAsync(client, body, timeout.Token).ConfigureAwait(false);
        timeout.CancelAfter(idleLimit);
        var content = response.Content;
        var mime = content.Headers.ContentType?.MediaType;
        if (mime is "application/json" or "application/problem+json")
        {
            var root = await WireJson.ReadAsync(content, timeout.Token).ConfigureAwait(false);
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var packet in root.EnumerateArray())
                    Accept(packet);
            }
            else
                Accept(root);
        }
        else
        {
            await using var stream = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            if (protocol == ProviderKind.Ollama || mime == "application/x-ndjson")
            {
                await foreach (var packet in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream,
                                   topLevelValues: true, cancellationToken: timeout.Token).ConfigureAwait(false))
                {
                    timeout.CancelAfter(idleLimit);
                    Accept(packet);
                    while (_deltas.TryDequeue(out var delta))
                        yield return delta;
                    if (_terminal)
                        break;
                }
            }
            else
            {
                await foreach (var item in SseParser.Create(stream).EnumerateAsync(timeout.Token).ConfigureAwait(false))
                {
                    if (item.Data.AsSpan().Trim().SequenceEqual("[DONE]"))
                    {
                        if (protocol == ProviderKind.OpenAI)
                            _finished = true;
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(item.Data))
                        continue;
                    var pending = PendingCharacters;
                    Accept(JsonElement.Parse(item.Data), item.EventType);
                    if (_deltas.Count > 0 || _calls.Count > 0 || PendingCharacters != pending)
                        timeout.CancelAfter(idleLimit);
                    while (_deltas.TryDequeue(out var delta))
                        yield return delta;
                    if (_terminal)
                        break;
                }
            }
        }

        if (_finished)
        {
            if (_prefix is { Length: > 0 })
                Append(_prefix);
            FlushRepeat();
        }
        while (_deltas.TryDequeue(out var delta))
            yield return delta;
        token.ThrowIfCancellationRequested();
        if (!_finished && !_terminal)
            throw new ProviderException("The provider closed its stream before completion.", true);
    }

    private void Accept(JsonElement packet, string? eventType = null)
    {
        if (packet.ValueKind != JsonValueKind.Object)
            throw new ProviderException("The provider returned an invalid response.");
        var kind = packet.Text("type") ?? eventType;
        if (kind is "error" or "response.failed" || packet.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            var error = kind == "response.failed" ? packet.Field("response").Field("error") : packet.Field("error");
            if (error.ValueKind != JsonValueKind.Undefined && ProviderException.Classify(error.GetRawText()) is { } classified)
                throw classified;
            var code = error.Number("code") ?? (error.Text("type") ?? error.Text("code")) switch
            {
                "rate_limit_error" or "rate_limit_exceeded" => 429,
                "overloaded_error" or "server_error" => 503,
                "authentication_error" => 401,
                "insufficient_quota" => 402,
                _ => 0
            };
            throw code > 0 ? ProviderException.FromStatus((HttpStatusCode)code)
                : new ProviderException("The provider reported an error while generating a response.");
        }

        switch (protocol)
        {
            case ProviderKind.OpenAI: Chat(packet); break;
            case ProviderKind.Responses: Responses(packet, kind); break;
            case ProviderKind.Anthropic: Anthropic(packet, kind); break;
            case ProviderKind.Gemini: Gemini(packet); break;
            case ProviderKind.Ollama: Ollama(packet); break;
        }
    }

    private void Append(string? text, bool reasoning = false)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var buffer = reasoning ? _reasoning : _text;
        if (text.Length > 8 * 1024 * 1024 - buffer.Length)
            throw new ProviderException("The provider output exceeded the response size limit.");
        buffer.Append(text);
        _deltas.Enqueue(new(reasoning ? TurnEventKind.Reasoning : TurnEventKind.Text, text));
    }

    private PendingCall Call(int index)
    {
        if (_calls.TryGetValue(index, out var call))
            return call;
        if (_calls.Count >= 64)
            throw new ProviderException("The provider requested too many tools at once.");
        _calls.Add(index, call = new());
        return call;
    }

    private void CheckFinish(string? reason)
    {
        if (reason is "length" or "max_tokens" or "MAX_TOKENS" or "model_context_window_exceeded")
            _finishError = new ProviderException("The model reached its token limit. Increase the output limit or shorten the conversation.");
        if (reason is "content_filter" or "SAFETY" or "PROHIBITED_CONTENT" or "BLOCKLIST" or "RECITATION")
            _finishError = new ProviderException("The provider declined to complete this request.");
    }

    internal ChatMessage BuildMessage()
    {
        if (_finishError is not null)
            throw _finishError;
        if (_text.Length == 0 && _calls.Count == 0)
            throw new ProviderException("The model returned no response text or tool calls.");
        var calls = _calls.Values.Select(c => c.Build()).ToArray();
        if (calls.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != calls.Length)
            throw new ProviderException("The model returned duplicate tool call IDs.");
        return new(Role.Assistant, _text.ToString(), calls.Length == 0 ? null : calls,
            Reasoning: _reasoning.Length == 0 ? null : _reasoning.ToString()) { LocalAnswerPrefix = _localAnswerPrefix };
    }

    private sealed class PendingCall
    {
        private readonly StringBuilder _arguments = new();
        internal string? Id { get; set; }
        internal string? Name { get; set; }
        internal string? Signature { get; set; }

        internal void Arguments(string? value, bool replace = false)
        {
            if (string.IsNullOrEmpty(value))
                return;
            if (replace)
                _arguments.Clear();
            if (value.Length > 1024 * 1024 - _arguments.Length)
                throw new ProviderException("The model requested a tool with oversized arguments.");
            _arguments.Append(value);
        }

        internal ToolCall Build()
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 256 || Id?.Length > 512)
                throw new ProviderException("The model returned an invalid tool call.");
            var id = string.IsNullOrWhiteSpace(Id) ? $"call_{Guid.NewGuid():N}" : Id;
            var arguments = _arguments.Length > 0 ? _arguments.ToString() : "{}";
            WireJson.Object(arguments);
            return new(id, Name, arguments, Signature);
        }
    }
}
