using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed partial class ScrollContextManager
{
    public const string LongToolResult = "scroll_output";

    // Large owner-authorized results live in the original tool row. Keep the extra text out of
    // subsequent requests even if the owner later disables ordinary tool result pruning.
    public ChatMessage PreviewLongResult(ChatMessage message, int contextSize, long? seq = null)
    {
        if (message is not { Role: Role.Tool, ContextTag: LongToolResult }) return message;
        int bytes = Math.Min(_options.ToolPreviewBytes, Math.Clamp(contextSize / 4, 512, 24_000));
        if (Encoding.UTF8.GetByteCount(message.Text) <= bytes) return message;
        string id = JsonSerializer.Serialize(message.ToolCallId);
        string pointer = seq is { } position ? Pointer(message, position)
            : id.Length <= 256 ? $"recall_history(op=\"recall_tool\", tool_call_id={id})" : "recall_history";
        string suffix = _chinese ? $"\n[已保存更长的结果。用 {pointer} 查看。]" :
            $"\n[Longer result saved in history. Use {pointer}.]";
        int end = TextBounds.Utf8Prefix(message.Text, bytes - Encoding.UTF8.GetByteCount(suffix));
        return message with { Text = message.Text[..end] + suffix };
    }

    public static ChatMessage WithoutLongResult(ChatMessage message) =>
        message is { Role: Role.Tool, ContextTag: LongToolResult }
            ? message with { Text = "[Long tool result omitted. Inspect this chat's saved history.]" }
            : message;
}
