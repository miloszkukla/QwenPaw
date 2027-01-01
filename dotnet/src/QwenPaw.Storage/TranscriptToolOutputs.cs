using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // agentscope_msg_to_message keeps the original assistant role even when
    // splitting its tool result into a separate public message. A recognizable
    // envelope can still contain an opaque result, unsuitable for Scroll replay.
    private static bool TryTranscriptToolOutput(JsonElement envelope, string role,
        [NotNullWhen(true)] out ChatMessage? result, out string? state, out bool understood)
    {
        result = null;
        state = null;
        understood = false;
        if (role is not ("assistant" or "tool") ||
            Field(envelope, "type") is not ("plugin_call_output" or "function_call_output" or "mcp_tool_call_output") ||
            (envelope.TryGetProperty("role", out _) && Field(envelope, "role") != role) ||
            !envelope.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
            content.GetArrayLength() != 1 || !UniqueFields(envelope))
            return false;

        var block = content[0];
        if (Field(block, "type") != "data" || !block.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object || !UniqueFields(block) || !UniqueFields(data) ||
            (block.TryGetProperty("delta", out var delta) && delta.ValueKind != JsonValueKind.False) ||
            block.EnumerateObject().Any(p => p.Name is not ("type" or "data" or "delta" or "index" or
                "msg_id" or "object" or "status")) ||
            data.EnumerateObject().Any(p => p.Name is not ("call_id" or "name" or "output" or "state" or "is_error") &&
                !(role == "tool" && p.Name == "run_id")))
            return false;

        var id = Field(data, "call_id");
        var name = Field(data, "name");
        var status = Field(envelope, "status");
        var toolState = Field(data, "state");
        if (!IsOutputIdentifier(id) || !IsOutputIdentifier(name) || Field(data, "output") is not { } output ||
            (envelope.TryGetProperty("status", out _) &&
                status is not ("completed" or "failed" or "in_progress" or "created" or "cancelled")) ||
            (data.TryGetProperty("state", out _) &&
                toolState is not ("running" or "success" or "error" or "failed" or "cancelled" or "denied" or "interrupted")))
            return false;

        var error = toolState is "error" or "failed" or "cancelled" or "denied" or "interrupted";
        if (data.TryGetProperty("is_error", out var flag))
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                (toolState != null && flag.GetBoolean() != error))
                return false;
            error = flag.GetBoolean();
        }

        state = toolState;
        result = new ChatMessage(Role.Tool, TranscriptToolText(output, out understood),
            ToolCallId: id, ToolName: name, IsError: error || status == "failed",
            IsPartial: status is "in_progress" or "created" or "cancelled");
        return true;
    }

    private static bool IsOutputIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool UniqueFields(JsonElement item)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
            if (!names.Add(field.Name)) return false;
        return true;
    }

    private static bool IsOutputTime(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _);

    // Upstream JSON-encodes a list of AgentScope blocks into a string.
    // Bare JSON is also a valid result. Only unwrap the complete text-only
    // writer shape, leaving unknown fields, mixed media and malformed data intact.
    private static string TranscriptToolText(string output, out bool understood)
    {
        var trimmed = output.AsSpan().TrimStart();
        understood = trimmed.IsEmpty || trimmed[0] is not ('[' or '{');
        if (!output.StartsWith('[') || !output.EndsWith(']')) return output;
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 2
            });
            var blocks = document.RootElement;
            if (blocks.GetArrayLength() == 0) return output;
            var parts = new List<string>();
            foreach (var block in blocks.EnumerateArray())
            {
                if (Field(block, "type") != "text" || block.GetPropertyCount() != 5 ||
                    Field(block, "text") is not { } text || !IsOutputIdentifier(Field(block, "id")) ||
                    !block.TryGetProperty("created_at", out var created) || !IsOutputTime(created) ||
                    !block.TryGetProperty("finished_at", out var finished) ||
                    (finished.ValueKind != JsonValueKind.Null && !IsOutputTime(finished)))
                    return output;
                if (text.Length != 0) parts.Add(text);
            }
            understood = true;
            return string.Join("\n", parts);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return output;
        }
    }
}
