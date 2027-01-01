using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

internal sealed partial class ModelResponse
{
    private void Chat(JsonElement root)
    {
        ReadUsage(root.Field("usage"));
        foreach (var choice in root.Items("choices"))
        {
            if (choice.Number("index") is > 0)
                continue;
            var whole = choice.Field("message").ValueKind == JsonValueKind.Object;
            var delta = choice.Field(whole ? "message" : "delta");
            Append(delta.Text("reasoning_content") ?? delta.Text("reasoning"), true);
            AppendChatText(delta.Text("content") ?? delta.Text("refusal"));
            foreach (var block in delta.Items("content"))
                AppendChatText(block.Text("text") ?? block.Text("refusal"));

            var position = 0;
            foreach (var item in delta.Items("tool_calls"))
            {
                var call = Call(item.Number("index") ?? position);
                var function = item.Field("function");
                if (item.Text("id") is { Length: > 0 } id && id != call.Id)
                    call.Id += id;
                if (function.Text("name") is { Length: > 0 } name && name != call.Name)
                    call.Name += name;
                call.Arguments(Arguments(function, "arguments"));
                position++;
            }
            if (choice.Text("finish_reason") is { Length: > 0 } reason)
            {
                CheckFinish(reason);
                _finished = true;
            }
            if (whole)
                _finished = true;
            break;
        }
    }

    private string? _prefix = budgetedReasoning ? "" : null;
    private string? _localAnswerPrefix;
    private List<string>? _possibleRepeat;
    private int _repeatLength;
    private (int? Line, int Repeat) PendingCharacters => (_prefix?.Length, _repeatLength);

    // A managed model can finish its thought in the content channel after the server
    // has already closed it at the reasoning budget. Defer one short plain line and
    // at most one exact repeat. Never parse markup from an arbitrary provider.
    private void AppendChatText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        if (_prefix is null || _reasoning.Length == 0)
        {
            _prefix = null;
            AppendAnswer(text);
            return;
        }

        const int lineLimit = 256;
        const string crlf = "\r\n</think>\r\n\r\n";
        var take = Math.Min(text.Length, lineLimit + crlf.Length + 1 - _prefix.Length);
        var candidate = string.Concat(_prefix, text.AsSpan(0, take));
        var split = candidate.AsSpan().IndexOfAny('\r', '\n');
        var first = split < 0 ? candidate.AsSpan() : candidate.AsSpan(0, split);
        if (first.Length <= lineLimit && !first.ContainsAny('<', '~', '`'))
        {
            if (split < 0)
            {
                _prefix = candidate;
                return;
            }
            var marker = candidate[split] == '\r' ? crlf : "\n</think>\n\n";
            var rest = candidate.AsSpan(split);
            if (marker.AsSpan().StartsWith(rest, StringComparison.Ordinal))
            {
                _prefix = candidate;
                return;
            }
            if (!first.IsWhiteSpace() && rest.StartsWith(marker, StringComparison.Ordinal)
                && !char.IsWhiteSpace(rest[marker.Length]))
            {
                _localAnswerPrefix = candidate[..(split + marker.Length)];
                _possibleRepeat = [];
                candidate = candidate[(split + marker.Length)..];
            }
        }
        _prefix = null;
        AppendAnswer(candidate);
        AppendAnswer(text[take..]);
    }

    private void AppendAnswer(string text)
    {
        if (text.Length == 0)
            return;
        if (_possibleRepeat is not null)
        {
            var prefix = _localAnswerPrefix!;
            var remaining = prefix.AsSpan(_repeatLength);
            if (remaining.StartsWith(text, StringComparison.Ordinal))
            {
                _possibleRepeat.Add(text);
                _repeatLength += text.Length;
                return;
            }
            if (text.Length > remaining.Length && text.AsSpan().StartsWith(remaining, StringComparison.Ordinal)
                && !char.IsWhiteSpace(text[remaining.Length]))
            {
                _localAnswerPrefix = prefix + prefix;
                _possibleRepeat = null;
                _repeatLength = 0;
                text = text[remaining.Length..];
            }
            else
                FlushRepeat();
        }
        Append(text);
    }

    private void FlushRepeat()
    {
        if (_possibleRepeat is null)
            return;
        foreach (var piece in _possibleRepeat)
            Append(piece);
        _possibleRepeat = null;
        _repeatLength = 0;
    }

    private void ReadUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
            return;
        var cached = usage.Number("prompt_cache_hit_tokens") ?? usage.Field("prompt_tokens_details").Number("cached_tokens")
            ?? usage.Field("input_tokens_details").Number("cached_tokens");
        Usage = new(usage.Number("prompt_tokens") ?? usage.Number("input_tokens") ?? Usage?.InputTokens ?? 0,
            usage.Number("completion_tokens") ?? usage.Number("output_tokens") ?? Usage?.OutputTokens ?? 0,
            cached ?? Usage?.CachedTokens ?? 0);
    }

    private void Responses(JsonElement root, string? kind)
    {
        var index = root.Number("output_index") ?? 0;
        switch (kind)
        {
            case "response.output_text.delta":
            case "response.refusal.delta":
                Append(root.Text("delta"));
                break;
            case "response.reasoning_summary_text.delta":
            case "response.reasoning_text.delta":
                Append(root.Text("delta"), true);
                break;
            case "response.output_item.added":
                ResponseItem(root.Field("item"), index, false);
                break;
            case "response.output_item.done":
                ResponseItem(root.Field("item"), index, true);
                break;
            case "response.function_call_arguments.delta":
                Call(index).Arguments(root.Text("delta"));
                break;
            case "response.function_call_arguments.done":
                var call = Call(index);
                call.Name ??= root.Text("name");
                call.Arguments(root.Text("arguments"), true);
                break;
            case "response.completed":
                CompleteResponse(root.Field("response"));
                break;
            case "response.incomplete":
            case "response.cancelled":
                _finishError = new ProviderException("The provider stopped before completing the response. Check the output limit.");
                CompleteResponse(root.Field("response"));
                break;
            default:
                if (root.Field("output").ValueKind == JsonValueKind.Array)
                    CompleteResponse(root);
                break;
        }
    }

    private void CompleteResponse(JsonElement response)
    {
        if (response.Text("status") is { } status && status != "completed")
            _finishError ??= new ProviderException("The provider returned an incomplete response.");
        ReadUsage(response.Field("usage"));
        bool replayText = _text.Length == 0;
        bool replaySummary = _reasoning.Length == 0;
        int index = 0;
        foreach (var item in response.Items("output"))
        {
            ResponseItem(item, index++, true);
            if (replayText && item.Text("type") == "message")
                foreach (var part in item.Items("content"))
                    Append(part.Text("text") ?? part.Text("refusal"));
            if (replaySummary && item.Text("type") == "reasoning")
                foreach (var part in item.Items("summary"))
                    Append(part.Text("text"), true);
        }
        _terminal = true;
    }

    private void ResponseItem(JsonElement item, int index, bool done)
    {
        if (item.Text("type") == "function_call")
        {
            var call = Call(index);
            call.Id = item.Text("call_id") ?? call.Id ?? item.Text("id");
            call.Name = item.Text("name") ?? call.Name;
            call.Arguments(Arguments(item, "arguments"), done);
        }
        else if (done && item.Text("type") == "reasoning" && item.Text("encrypted_content") is { Length: > 0 })
            _replay[index] = item;
    }

    private static string? Arguments(JsonElement source, string key) => source.Field(key).ValueKind switch
    {
        JsonValueKind.String => source.Text(key),
        JsonValueKind.Object => source.Field(key).GetRawText(),
        JsonValueKind.Undefined => null,
        _ => throw new ProviderException("The model returned invalid tool arguments.")
    };
}
