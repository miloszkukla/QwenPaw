using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Acp;

internal sealed class TurnUpdates(RpcPeer peer, string sessionId)
{
    private readonly Dictionary<string, (int Text, int Thought)> _sent = [];
    private readonly HashSet<string> _calls = [];

    private Task SendAsync(object update, CancellationToken token) =>
        peer.NotifyAsync("session/update", new { sessionId, update }, token);

    internal async Task MessageAsync(ChatMessage message, CancellationToken token)
    {
        switch (message.Role)
        {
            case Role.User:
                if (message.Text.Length > 0)
                    await ChunkAsync("user_message_chunk", message.Text, token).ConfigureAwait(false);
                foreach (var file in message.Attachments ?? [])
                    await SendAsync(new { sessionUpdate = "user_message_chunk", content = PromptBlocks.Media(file) }, token)
                        .ConfigureAwait(false);
                break;
            case Role.Assistant:
                var prior = _sent.GetValueOrDefault(message.Id);
                var reasoning = message.Reasoning ?? "";
                if (reasoning.Length > prior.Thought)
                    await ChunkAsync("agent_thought_chunk", reasoning[prior.Thought..], token).ConfigureAwait(false);
                var visible = EvictionIndex.VisibleText(message);
                if (visible.Length > prior.Text)
                    await ChunkAsync("agent_message_chunk", visible[prior.Text..], token).ConfigureAwait(false);
                _sent[message.Id] = (Math.Max(prior.Text, visible.Length), Math.Max(prior.Thought, reasoning.Length));
                foreach (var call in message.ToolCalls ?? [])
                    await ToolAsync(call, token).ConfigureAwait(false);
                break;
            case Role.Tool when message.ToolCallId is { } id:
                if (!_calls.Contains(id))
                    await ToolAsync(new ToolCall(id, message.ToolName ?? "tool", "{}"), token).ConfigureAwait(false);
                await SendAsync(new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = id,
                    status = message.IsError ? "failed" : "completed",
                    content = new[] { new { type = "content", content = new { type = "text", text = message.Text } } }
                }, token).ConfigureAwait(false);
                break;
        }
    }

    private async Task ChunkAsync(string sessionUpdate, string text, CancellationToken token)
    {
        // Keep frames bounded even when a client loads a very large stored message.
        for (int start = 0; start < text.Length;)
        {
            int end = Math.Min(text.Length, start + 65536);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
                end--;
            await SendAsync(new { sessionUpdate, content = new { type = "text", text = text[start..end] } }, token)
                .ConfigureAwait(false);
            start = end;
        }
    }

    internal Task ToolAsync(ToolCall call, CancellationToken token) =>
        _calls.Add(call.Id) ? SendAsync(Tool(call, true), token) : Task.CompletedTask;

    internal static Dictionary<string, object> Tool(ToolCall call, bool start)
    {
        var tool = new Dictionary<string, object>
        {
            ["toolCallId"] = call.Id,
            ["title"] = call.Name,
            ["status"] = "pending",
            ["kind"] = call.Name switch
            {
                "read_file" or "view_image" => "read",
                "write_file" or "edit_file" or "append_file" => "edit",
                "execute_shell_command" => "execute",
                "web_fetch" => "fetch",
                "web_search" or "grep_search" or "glob_search" or "recall_history" => "search",
                _ => "other"
            }
        };
        if (start)
            tool.Add("sessionUpdate", "tool_call");
        try { tool.Add("rawInput", JsonElement.Parse(call.Arguments)); }
        catch (JsonException) { tool.Add("rawInput", call.Arguments); }
        return tool;
    }

    internal Task UsageAsync(TokenUsage usage, int contextSize, CancellationToken token) =>
        SendAsync(new { sessionUpdate = "usage_update", used = usage.InputTokens, size = contextSize }, token);
}
