using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

namespace QwenPaw.Providers;

internal static class RequestBody
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static string Create(Endpoint endpoint, IReadOnlyList<ChatMessage> history,
        IReadOnlyCollection<ToolDefinition> tools, IReadOnlyDictionary<string, JsonElement[]> replay)
    {
        var profile = ProviderGeneration.ForRequest(endpoint.Profile);
        if (string.IsNullOrWhiteSpace(profile.Model) || profile.MaxTokens < 1)
            throw new ProviderException("Choose a model and a positive output token limit.");

        var messages = RequestMedia.Prepare(history, endpoint.Protocol, textOnly: profile.Id == "qwenpaw-local");
        var declarations = tools.Select(t => new { name = t.Name, description = t.Description, schema = WireJson.Object(t.Schema) })
            .ToArray();
        var system = string.Join("\n\n", messages.Where(m => m.Role == Role.System).Select(m => m.Text));
        var payload = new Dictionary<string, object>();
        if (endpoint.Protocol != ProviderKind.Gemini)
        {
            payload["model"] = profile.Model;
            payload["stream"] = true;
        }
        if (endpoint.Protocol is not (ProviderKind.Gemini or ProviderKind.Ollama))
        {
            if (profile.Temperature is { } temp) payload["temperature"] = temp;
            if (profile.TopP is { } topP) payload["top_p"] = topP;
            if (profile.TopK is { } topK) payload["top_k"] = topK;
            if (profile.FrequencyPenalty is { } frequency) payload["frequency_penalty"] = frequency;
            if (profile.PresencePenalty is { } presence) payload["presence_penalty"] = presence;
            if (profile.Seed is { } seed) payload["seed"] = seed;
            if (profile.Stop is { } stops)
                payload[endpoint.Protocol == ProviderKind.Anthropic ? "stop_sequences" : "stop"] = stops;
        }

        if (endpoint.Protocol is ProviderKind.OpenAI or ProviderKind.Responses)
        {
            if (!string.IsNullOrWhiteSpace(profile.ServiceTier))
                payload["service_tier"] = profile.ServiceTier;
            if (!string.IsNullOrWhiteSpace(profile.ReasoningEffort))
            {
                if (endpoint.Protocol == ProviderKind.Responses)
                    payload["reasoning"] = new { effort = profile.ReasoningEffort };
                else if (profile.ReasoningEffort is "none" or "off" && new Uri(endpoint.BaseUrl).Host.EndsWith(".aliyuncs.com", StringComparison.Ordinal))
                    payload["enable_thinking"] = false;
                else
                    payload["reasoning_effort"] = profile.ReasoningEffort;
            }
        }

        switch (endpoint.Protocol)
        {
            case ProviderKind.OpenAI:
            case ProviderKind.Ollama:
                bool ollama = endpoint.Protocol == ProviderKind.Ollama;
                if (ollama)
                    payload["options"] = new
                    {
                        num_predict = profile.MaxTokens, temperature = profile.Temperature,
                        num_ctx = profile.ContextSize > 0 ? (int?)profile.ContextSize : null,
                        top_p = profile.TopP, top_k = profile.TopK, frequency_penalty = profile.FrequencyPenalty,
                        presence_penalty = profile.PresencePenalty, seed = profile.Seed, stop = profile.Stop
                    };
                else
                {
                    payload[CompletionLimit(profile.Model)] = profile.MaxTokens;
                    payload["stream_options"] = new { include_usage = true };
                }
                var host = new Uri(endpoint.BaseUrl).Host;
                payload["messages"] = messages.Select(m => Chat(m, ollama, host));
                if (tools.Count > 0)
                    payload["tools"] = declarations.Select(t => new
                    {
                        type = "function",
                        function = new { t.name, t.description, parameters = t.schema }
                    });
                break;

            case ProviderKind.Responses:
                payload["store"] = false;
                payload["max_output_tokens"] = profile.MaxTokens;
                payload["input"] = ResponseItems(messages, replay);
                if (tools.Count > 0)
                    payload["tools"] = declarations.Select(t => new
                    {
                        type = "function", t.name, t.description, parameters = t.schema, strict = false
                    });
                break;

            case ProviderKind.Anthropic:
                if (system.Length > 0)
                    payload["system"] = system;
                payload["max_tokens"] = profile.MaxTokens;
                payload["messages"] = Blocks(messages, false);
                if (tools.Count > 0)
                    payload["tools"] = declarations.Select(t => new { t.name, t.description, input_schema = t.schema });
                break;

            case ProviderKind.Gemini:
                if (system.Length > 0)
                    payload["systemInstruction"] = new { parts = new[] { new { text = system } } };
                payload["generationConfig"] = new
                {
                    maxOutputTokens = profile.MaxTokens, temperature = profile.Temperature,
                    topP = profile.TopP, topK = profile.TopK, frequencyPenalty = profile.FrequencyPenalty,
                    presencePenalty = profile.PresencePenalty, seed = profile.Seed, stopSequences = profile.Stop
                };
                payload["contents"] = Blocks(messages, true);
                if (tools.Count > 0)
                    payload["tools"] = new[]
                    {
                        new
                        {
                            functionDeclarations = declarations.Select(t => new
                            {
                                t.name, t.description, parametersJsonSchema = t.schema
                            })
                        }
                    };
                break;

            default:
                throw new ProviderException("Unsupported model provider.");
        }

        return JsonSerializer.Serialize(payload, Options);
    }

    private static string CompletionLimit(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.Length > 1 && name[0] == 'o' && char.IsAsciiDigit(name[1]))
            return "max_completion_tokens";
        if (name.StartsWith("gpt-", StringComparison.Ordinal)
            && int.TryParse(new string(name.Skip(4).TakeWhile(char.IsAsciiDigit).ToArray()), out var version) && version >= 5)
            return "max_completion_tokens";
        return "max_tokens";
    }

    private static object Chat(ChatMessage message, bool ollama, string host)
    {
        var result = new Dictionary<string, object>
        {
            ["role"] = message.Role.ToString().ToLowerInvariant(),
            ["content"] = ollama ? message.Text : Content(message, ProviderKind.OpenAI)
        };
        if (ollama && message.Attachments is { Length: > 0 } attachments)
            result["images"] = attachments.Select(x => x.DataBase64);
        if (message.Role == Role.Tool)
            result[ollama ? "tool_name" : "tool_call_id"] = (ollama ? message.ToolName : message.ToolCallId) ?? "";
        if (message.ToolCalls is { Length: > 0 } calls)
        {
            if (message.Reasoning is { Length: > 0 } reasoning && (ollama || host == "api.deepseek.com"))
                result[ollama ? "thinking" : "reasoning_content"] = reasoning;
            result["tool_calls"] = calls.Select((c, i) => new
            {
                id = ollama ? null : c.Id,
                type = "function",
                function = new
                {
                    index = ollama ? (int?)i : null,
                    name = c.Name, arguments = ollama ? (object)WireJson.Object(c.Arguments) : c.Arguments
                }
            });
        }
        return result;
    }

    private static object Content(ChatMessage message, ProviderKind protocol)
    {
        if (message.Attachments is not { Length: > 0 } files)
            return message.Text;
        var blocks = new List<object>();
        if (message.Text.Length > 0)
            blocks.Add(new { type = protocol == ProviderKind.Responses ? "input_text" : "text", text = message.Text });
        blocks.AddRange(files.Select(file => RequestMedia.Part(file, protocol)));
        return blocks;
    }

    private static IEnumerable<object> ResponseItems(IEnumerable<ChatMessage> messages,
        IReadOnlyDictionary<string, JsonElement[]> replay)
    {
        foreach (var m in messages)
        {
            if (m.Role == Role.Tool)
            {
                yield return new { type = "function_call_output", call_id = m.ToolCallId, output = m.Text };
                continue;
            }

            // Preserve provider-generated reasoning items only within this request's stateless tool loop.
            if (replay.TryGetValue(m.Id, out var reasoning))
                foreach (var item in reasoning)
                    yield return item;

            if (m.Text.Length > 0 || m.Attachments is { Length: > 0 })
                yield return new { role = m.Role.ToString().ToLowerInvariant(), content = Content(m, ProviderKind.Responses) };
            foreach (var call in m.ToolCalls ?? [])
                yield return new { type = "function_call", call_id = call.Id, name = call.Name, arguments = call.Arguments };
        }
    }

    private static List<object> Blocks(ChatMessage[] messages, bool gemini)
    {
        var protocol = gemini ? ProviderKind.Gemini : ProviderKind.Anthropic;
        var result = new List<object>();
        string? lastRole = null;
        var parts = new List<object>();
        foreach (var m in messages)
        {
            if (m.Role == Role.System)
                continue;
            var role = m.Role == Role.Assistant ? gemini ? "model" : "assistant" : "user";
            if (role != lastRole)
            {
                lastRole = role;
                parts = [];
                result.Add(gemini ? new { role, parts } : new { role, content = parts });
            }
            if (m.Role == Role.Tool)
            {
                parts.Add(gemini
                    ? new
                    {
                        functionResponse = new
                        {
                            id = m.ToolCallId, name = m.ToolName,
                            response = new Dictionary<string, string> { [m.IsError ? "error" : "result"] = m.Text }
                        }
                    }
                    : new { type = "tool_result", tool_use_id = m.ToolCallId, content = m.Text, is_error = m.IsError });
                continue;
            }

            if (m.Text.Length > 0)
                parts.Add(gemini ? new { text = m.Text } : new { type = "text", text = m.Text });
            foreach (var file in m.Attachments ?? [])
                parts.Add(RequestMedia.Part(file, protocol));
            foreach (var call in m.ToolCalls ?? [])
            {
                var arguments = WireJson.Object(call.Arguments);
                parts.Add(gemini
                    ? new
                    {
                        functionCall = new { id = call.Id, name = call.Name, args = arguments },
                        thoughtSignature = call.ThoughtSignature
                    }
                    : new { type = "tool_use", id = call.Id, name = call.Name, input = arguments });
            }
        }
        return result;
    }
}
