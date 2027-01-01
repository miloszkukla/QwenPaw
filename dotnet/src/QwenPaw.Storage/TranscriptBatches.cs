using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private sealed record TranscriptPart(string Turn, long Ordinal, string Role, string Payload, ChatMessage Message);

    // Upstream emits a separate public message for each call and each receipt.
    // Buffer one bounded group, then write every original row, even on failure.
    private sealed class TranscriptBatches(Action<TranscriptPart> append)
    {
        private sealed record Origin(string Turn, string Id, string Sender, string Type);
        private readonly List<TranscriptPart> _pending = [];
        private long _remaining = TranscriptToolGroup.MaxBytes;
        private Origin? _origin;

        internal void Add(TranscriptPart part, JsonElement envelope, bool completed)
        {
            var origin = completed ? Identify(part, envelope) : null;
            if (origin != _origin) Flush();
            if (origin == null || _remaining < 0)
            {
                append(part);
                return;
            }
            _origin = origin;
            _remaining -= Encoding.UTF8.GetByteCount(part.Payload);
            if (_remaining < 0 || _pending.Count >= 2 * TranscriptToolGroup.MaxCalls ||
                _pending.Count > 0 && part.Ordinal != _pending[^1].Ordinal + 1)
            {
                foreach (var previous in _pending) append(previous);
                _pending.Clear();
                _remaining = -1;
                append(part);
                return;
            }
            _pending.Add(part);
        }

        internal void Flush()
        {
            if (_pending.Count >= 4 && _pending.Count % 2 == 0)
            {
                var id = Guid.NewGuid();
                var marked = _pending.Select((part, i) => part.Message with
                {
                    TranscriptGroup = new(id, _pending.Count / 2, i)
                }).ToArray();
                if (TranscriptToolGroup.TryCombine(marked, out _))
                    for (int i = 0; i < _pending.Count; i++)
                        _pending[i] = _pending[i] with { Message = marked[i] };
            }
            foreach (var part in _pending) append(part);
            _pending.Clear();
            _remaining = TranscriptToolGroup.MaxBytes;
            _origin = null;
        }

        private static Origin? Identify(TranscriptPart part, JsonElement envelope)
        {
            if (part.Role != "assistant" || Field(envelope, "role") != part.Role ||
                Field(envelope, "id") != part.Message.Id || Field(envelope, "status") != "completed" ||
                !envelope.TryGetProperty("metadata", out var meta) ||
                Field(meta, "original_id") is not { Length: > 0 and <= 512 } original ||
                Field(meta, "original_name") is not { Length: > 0 and <= 512 } sender ||
                !IsOutputIdentifier(original) || !IsOutputIdentifier(sender) || !UniqueFields(meta) || !UniqueFields(envelope))
                return null;
            var type = Field(envelope, "type");
            if (part.Message.Role == Role.Tool &&
                type is "plugin_call_output" or "function_call_output" or "mcp_tool_call_output")
                return new(part.Turn, original, sender, type[..^"_output".Length]);
            if (part.Message.ToolCalls is not [_] || type is not ("plugin_call" or "function_call" or "mcp_tool_call"))
                return null;
            var blocks = envelope.GetProperty("content");
            if (blocks.GetArrayLength() != 1 || Field(blocks[0], "type") != "data" || !UniqueFields(blocks[0]) ||
                blocks[0].TryGetProperty("delta", out var delta) && delta.ValueKind != JsonValueKind.False ||
                !blocks[0].TryGetProperty("data", out var data) || Field(data, "arguments") == null ||
                data.GetPropertyCount() != 3 || !UniqueFields(data))
                return null;
            return new(part.Turn, original, sender, type);
        }
    }
}
