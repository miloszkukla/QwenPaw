using System.Text.Json;

namespace QwenPaw.Providers;

internal sealed partial class ModelResponse
{
    private void Ollama(JsonElement root)
    {
        var message = root.Field("message");
        Append(message.Text("thinking"), true);
        Append(message.Text("content"));
        foreach (var item in message.Items("tool_calls"))
        {
            var function = item.Field("function");
            var call = Call(item.Number("index") ?? function.Number("index") ?? _calls.Count);
            call.Id ??= item.Text("id");
            call.Name ??= function.Text("name");
            call.Arguments(Arguments(function, "arguments"));
        }

        if (root.Field("done").ValueKind != JsonValueKind.True)
            return;
        CheckFinish(root.Text("done_reason"));
        if (root.Number("prompt_eval_count").HasValue || root.Number("eval_count").HasValue)
            Usage = new(root.Number("prompt_eval_count") ?? 0, root.Number("eval_count") ?? 0,
                root.Number("prompt_eval_cached_count") ?? 0);
        _terminal = true;
    }

    private void Gemini(JsonElement root)
    {
        if (root.Field("promptFeedback").Text("blockReason") is { Length: > 0 })
            throw new ProviderException("The provider declined to process this prompt.");
        var metadata = root.Field("usageMetadata");
        if (metadata.ValueKind == JsonValueKind.Object)
        {
            int input = metadata.Number("promptTokenCount") ?? Usage?.InputTokens ?? 0;
            int output = metadata.Number("totalTokenCount") is { } total
                ? Math.Max(0, total - input)
                : (metadata.Number("candidatesTokenCount") ?? 0) + (metadata.Number("thoughtsTokenCount") ?? 0);
            Usage = new(input, output, metadata.Number("cachedContentTokenCount") ?? Usage?.CachedTokens ?? 0);
        }

        foreach (var candidate in root.Items("candidates"))
        {
            if (candidate.Number("index") is > 0)
                continue;
            foreach (var part in candidate.Field("content").Items("parts"))
            {
                Append(part.Text("text"), part.Field("thought").ValueKind == JsonValueKind.True);
                if (part.Field("functionCall") is not { ValueKind: JsonValueKind.Object } function)
                    continue;
                if (function.Field("partialArgs").ValueKind != JsonValueKind.Undefined)
                    throw new ProviderException("This endpoint returned an incomplete Gemini tool call.");
                var call = Call(_calls.Count);
                call.Id = function.Text("id");
                call.Name = function.Text("name");
                call.Signature = part.Text("thoughtSignature");
                call.Arguments(Arguments(function, "args"));
            }

            if (candidate.Text("finishReason") is { Length: > 0 } reason && reason != "FINISH_REASON_UNSPECIFIED")
            {
                CheckFinish(reason);
                if (reason != "STOP")
                    _finishError ??= new ProviderException("Gemini stopped before completing the response.");
                _finished = true;
            }
            break;
        }
    }

    private void Anthropic(JsonElement root, string? kind)
    {
        var index = root.Number("index") ?? 0;
        switch (kind)
        {
            case "message_start":
                AnthropicUsage(root.Field("message").Field("usage"));
                break;
            case "content_block_start":
                AnthropicBlock(root.Field("content_block"), index);
                break;
            case "content_block_delta":
                var delta = root.Field("delta");
                switch (delta.Text("type"))
                {
                    case "text_delta": Append(delta.Text("text")); break;
                    case "thinking_delta": Append(delta.Text("thinking"), true); break;
                    case "input_json_delta": Call(index).Arguments(delta.Text("partial_json")); break;
                }
                break;
            case "message_delta":
                AnthropicUsage(root.Field("usage"));
                CheckFinish(root.Field("delta").Text("stop_reason"));
                break;
            case "message_stop":
                _terminal = true;
                break;
            case "message":
                CheckFinish(root.Text("stop_reason"));
                AnthropicUsage(root.Field("usage"));
                foreach (var block in root.Items("content"))
                    AnthropicBlock(block, index++);
                _terminal = true;
                break;
        }
    }

    private void AnthropicBlock(JsonElement block, int index)
    {
        switch (block.Text("type"))
        {
            case "thinking":
                Append(block.Text("thinking"), true);
                break;
            case "text":
                Append(block.Text("text"));
                break;
            case "tool_use":
                var call = Call(index);
                call.Id = block.Text("id");
                call.Name = block.Text("name");
                if (block.Field("input") is { ValueKind: JsonValueKind.Object } input && input.EnumerateObject().Any())
                    call.Arguments(input.GetRawText());
                break;
        }
    }

    private void AnthropicUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
            return;
        int cached = usage.Number("cache_read_input_tokens") ?? Usage?.CachedTokens ?? 0;
        int input = usage.Number("input_tokens") is { } count
            ? count + cached + (usage.Number("cache_creation_input_tokens") ?? 0)
            : Usage?.InputTokens ?? 0;
        Usage = new(input, usage.Number("output_tokens") ?? Usage?.OutputTokens ?? 0, cached);
    }
}
