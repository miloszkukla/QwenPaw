using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task DashScopeReassemblesInterleavedCallsAndEmitsEveryResultBeforeContinuing()
    {
        var handler = new ScriptedHandler(Sse(
            """{"choices":[{"index":0,"delta":{"role":"assistant","content":""}}]}""",
            """{"choices":[{"index":0,"delta":{"reasoning_content":"Looking"}}]}""",
            """{"choices":[{"index":0,"delta":{"content":"Checking …"}}]}""",
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_b","index":1,"function":{"name":"read_file","arguments":"{\"path\":"}},{"index":0,"id":"call_a","function":{"name":"read_","arguments":"{\"path\":\""}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"file","arguments":"abc.md\"}"}},{"index":1,"function":{"arguments":"\"def.md\"}"}}]},"finish_reason":"tool_calls"}]}""",
            """{"choices":[],"usage":{"prompt_tokens":35,"completion_tokens":11,"prompt_tokens_details":{"cached_tokens":20}}}""",
            "[DONE]"), Answer());
        using var client = new HttpClient(handler);
        var persisted = new List<ChatMessage>();
        var paths = new List<string>();
        var events = new List<TurnEvent>();

        Task<ChatMessage> Execute(ToolCall call, CancellationToken token)
        {
            Assert.Equal(paths.Count + 1, persisted.Count);
            var path = JsonElement.Parse(call.Arguments).GetProperty("path").GetString()!;
            paths.Add(path);
            return Task.FromResult(new ChatMessage(Role.Tool, path, ToolCallId: "incorrect"));
        }

        await foreach (var item in new AgentLoop(client).RunAsync(Turn(), Execute))
        {
            events.Add(item);
            if (item.Message is { } message)
                persisted.Add(message);
        }

        Assert.Equal(["abc.md", "def.md"], paths);
        Assert.Equal([Role.Assistant, Role.Tool, Role.Tool, Role.Assistant], persisted.Select(m => m.Role));
        Assert.Equal("Looking", persisted[0].Reasoning);
        Assert.Equal("Checking …", persisted[0].Text);
        Assert.Equal("call_a", persisted[1].ToolCallId);
        Assert.Equal("call_b", persisted[2].ToolCallId);
        Assert.Equal("read_file", persisted[2].ToolName);
        Assert.Equal("All done.", persisted[3].Text);
        Assert.Equal([new TokenUsage(35, 11, 20), new TokenUsage(50, 12)], events.Where(e => e.Usage != null).Select(e => e.Usage));
        Assert.Equal("Checking …All done.", string.Concat(events.Where(e => e.Kind == TurnEventKind.Text).Select(e => e.Text)));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/compatible-mode/v1/chat/completions", handler.Requests[0].Uri.AbsolutePath);
        var body = handler.Requests[1].Body;
        Assert.Equal("qwen-plus", body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        var messages = body.GetProperty("messages");
        Assert.Equal(5, messages.GetArrayLength());
        Assert.Equal("call_b", messages[4].GetProperty("tool_call_id").GetString());
        Assert.Equal("def.md", messages[4].GetProperty("content").GetString());
        Assert.False(messages[2].TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public async Task ResponsesUsesCallIdAndReplaysCompletedEncryptedReasoningOnce()
    {
        var profile = Qwen with { Kind = ProviderKind.Responses, BaseUrl = "https://example.test/v1/", Model = "gpt-5.1" };
        var handler = new ScriptedHandler(Sse(
            """{"type":"response.output_item.added","output_index":0,"item":{"id":"rs_1","type":"reasoning","encrypted_content":"unfinished"}}""",
            """{"type":"response.output_item.done","output_index":0,"item":{"id":"rs_1","type":"reasoning","summary":[],"encrypted_content":"done"}}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"read_file","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","output_index":1,"delta":"{\"path\":"}""",
            """{"type":"response.function_call_arguments.delta","output_index":1,"delta":"\"file\"}"}""",
            """{"type":"response.function_call_arguments.done","output_index":1,"arguments":"{\"path\":\"file\"}"}""",
            """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":8,"output_tokens":4,"input_tokens_details":{"cached_tokens":3}}}}"""),
            Sse(
            """{"type":"response.output_text.delta","delta":"Done."}""",
            """{"type":"response.completed","response":{"output":[{"type":"message","content":[{"type":"output_text","text":"Done."}]}]}}"""));
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn(profile));

        Assert.Equal("Done.", Assert.Single(events, e => e.Kind == TurnEventKind.Text).Text);
        Assert.Equal(new TokenUsage(8, 4, 3), Assert.Single(events, e => e.Kind == TurnEventKind.Usage).Usage);
        Assert.Equal("/v1/responses", handler.Requests[1].Uri.AbsolutePath);
        var data = handler.Requests[1].Body;
        Assert.False(data.GetProperty("store").GetBoolean());
        Assert.Equal(profile.MaxTokens, data.GetProperty("max_output_tokens").GetInt32());
        var input = data.GetProperty("input");
        Assert.Equal(5, input.GetArrayLength());
        Assert.Equal("done", input[2].GetProperty("encrypted_content").GetString());
        Assert.Equal("call_1", input[3].GetProperty("call_id").GetString());
        Assert.Equal("""{"path":"file"}""", input[3].GetProperty("arguments").GetString());
        Assert.Equal("function_call_output", input[4].GetProperty("type").GetString());
        Assert.Equal("call_1", input[4].GetProperty("call_id").GetString());
    }

    [Fact]
    public async Task AnthropicAccumulatesJsonBlocksAndMergesCacheCountersAcrossUsageFrames()
    {
        var profile = Qwen with { Kind = ProviderKind.Anthropic, BaseUrl = "https://example.test/v1/" };
        var handler = new ScriptedHandler(Sse(
            """{"type":"message_start","message":{"usage":{"input_tokens":10,"cache_read_input_tokens":9,"cache_creation_input_tokens":5,"output_tokens":1}}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"use_1","name":"read_file","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"x\"}"}}""",
            """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":8}}""",
            """{"type":"message_stop"}"""),
            Sse(
            """{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello"}}""",
            """{"type":"content_block_delta","delta":{"type":"text_delta","text":" world"}}""",
            """{"type":"message_stop"}"""));
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn(profile),
            (_, _) => Task.FromResult(new ChatMessage(Role.Tool, "Denied", IsError: true)));

        Assert.Equal(new TokenUsage(24, 8, 9), Assert.Single(events, e => e.Usage != null).Usage);
        Assert.Equal("Hello world", events[^1].Message!.Text);
        var sent = handler.Requests[1];
        Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        Assert.Equal("/v1/messages", sent.Uri.AbsolutePath);
        Assert.Equal("Be precise.", sent.Body.GetProperty("system").GetString());
        var messages = sent.Body.GetProperty("messages");
        Assert.Equal("x", messages[1].GetProperty("content")[0].GetProperty("input").GetProperty("path").GetString());
        Assert.Equal("user", messages[2].GetProperty("role").GetString());
        var result = messages[2].GetProperty("content")[0];
        Assert.Equal("use_1", result.GetProperty("tool_use_id").GetString());
        Assert.True(result.GetProperty("is_error").GetBoolean());
    }

    [Fact]
    public async Task GeminiPreservesFunctionIdsAndSignaturesForParallelCalls()
    {
        var profile = Qwen with { Kind = ProviderKind.Gemini, BaseUrl = "https://example.test", Model = "models/gemini-3" };
        var handler = new ScriptedHandler(Sse(
            """{"candidates":[{"content":{"parts":[{"thought":true,"text":"Thinking"},{"functionCall":{"id":"f1","name":"read_file","args":{"path":"a"}},"thoughtSignature":"opaque"},{"functionCall":{"id":"f2","name":"read_file","args":{"path":"b"}}}]},"finishReason":"STOP"}]}"""),
            Sse(
            """{"candidates":[{"content":{"parts":[{"text":"Read."}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":20,"candidatesTokenCount":4,"thoughtsTokenCount":6,"totalTokenCount":30,"cachedContentTokenCount":9}}"""));
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn(profile));
        Assert.Equal("Read.", events[^1].Message!.Text);
        Assert.Equal(new TokenUsage(20, 10, 9), Assert.Single(events, e => e.Usage != null).Usage);
        var sent = handler.Requests[1];
        Assert.Equal("/v1beta/models/gemini-3:streamGenerateContent?alt=sse", sent.Uri.PathAndQuery);
        var contents = sent.Body.GetProperty("contents");
        Assert.Equal("model", contents[1].GetProperty("role").GetString());
        Assert.Equal("opaque", contents[1].GetProperty("parts")[0].GetProperty("thoughtSignature").GetString());
        Assert.Equal("f1", contents[2].GetProperty("parts")[0].GetProperty("functionResponse").GetProperty("id").GetString());
        Assert.Equal("f2", contents[2].GetProperty("parts")[1].GetProperty("functionResponse").GetProperty("id").GetString());
        Assert.Equal("read_file", contents[2].GetProperty("parts")[1].GetProperty("functionResponse").GetProperty("name").GetString());
    }

    [Fact]
    public async Task OllamaNativeReadsNdjsonAndWritesObjectArguments()
    {
        var profile = Qwen with { Kind = ProviderKind.Ollama, BaseUrl = "http://127.0.0.1:11434/" };
        var handler = new ScriptedHandler(NdJson(
            """
            {"message":{"thinking":"Inspect","tool_calls":[{"function":{"index":0,"name":"read_file","arguments":{"path":"notes"}}}]},"done":false}
            {"message":{"content":""},"done":true,"prompt_eval_count":17,"eval_count":2,"prompt_eval_cached_count":4}
            """),
            NdJson(
            """
            {"message":{"content":"Native"},"done":false}
            {"message":{"content":" reply"},"done":true,"done_reason":"stop"}
            """));
        using var client = new HttpClient(handler);
        var events = await Collect(new(client), Turn(profile));
        Assert.Equal("Native reply", events[^1].Message!.Text);
        Assert.Equal(new TokenUsage(17, 2, 4), Assert.Single(events, e => e.Usage != null).Usage);
        var sent = handler.Requests[1];
        Assert.Equal("/api/chat", sent.Uri.AbsolutePath);
        var messages = sent.Body.GetProperty("messages");
        Assert.Equal("Inspect", messages[2].GetProperty("thinking").GetString());
        Assert.Equal("notes", messages[2].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetProperty("path").GetString());
        Assert.Equal("read_file", messages[3].GetProperty("tool_name").GetString());
    }
}
