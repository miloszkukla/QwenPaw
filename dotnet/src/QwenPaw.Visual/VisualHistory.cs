using System.Text;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Visual;

internal sealed record VisualBoundary(int End, int Rows, int SourceTokens, int Turns, int Cells);

/// <summary>Plan a contiguous prefix of complete native turns. Keep all request-only cues in place.</summary>
internal sealed class VisualHistory
{
    internal int First { get; private set; }
    internal List<VisualRow> Rows { get; } = [];
    internal List<VisualSource> Sources { get; } = [];
    internal List<VisualBoundary> Boundaries { get; } = [];

    internal static bool Closed(IReadOnlyList<ChatMessage> messages)
    {
        Dictionary<string, string> pending = new(StringComparer.Ordinal);
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == Role.Tool)
            {
                if (message.ToolCallId == null || !pending.Remove(message.ToolCallId, out var name) ||
                    message.ToolName != null && message.ToolName != name || message.ToolCalls is { Length: > 0 })
                    return false;
                continue;
            }
            if (pending.Count != 0 || !Enum.IsDefined(message.Role) || message.ToolCallId != null) return false;
            if (message.ToolCalls is not { Length: > 0 }) continue;
            if (message.Role != Role.Assistant) return false;
            foreach (var call in message.ToolCalls)
            {
                if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name) ||
                    !ids.Add(call.Id) || !pending.TryAdd(call.Id, call.Name))
                    return false;
            }
        }
        return pending.Count == 0;
    }

    private static string Body(ChatMessage message)
    {
        if (message.Role == Role.Tool)
            return $"[tool_result id={message.ToolCallId} name={message.ToolName} state={(message.IsError ? "error" : "ok")}]\n{message.Text}";
        if (message.ToolCalls is not { Length: > 0 }) return message.Text;
        var body = new StringBuilder(message.Text);
        foreach (var call in message.ToolCalls)
            body.Append("\n[tool_call id=").Append(call.Id).Append(" name=").Append(call.Name).Append("]\n").Append(call.Arguments);
        return body.ToString();
    }

    internal static VisualHistory? Plan(ChatMessage[] messages, VisualCompactOptions options, GlyphAtlas atlas,
        int pages, ITokenCounter counter, CancellationToken token)
    {
        bool Canonical(ChatMessage m) => m.ContextTag == null && (options.ContextMessageIds == null || options.ContextMessageIds.Contains(m.Id));
        int[] starts = Enumerable.Range(0, messages.Length).Where(i => messages[i].IsRequest && Canonical(messages[i])).ToArray();
        if (starts.Length <= options.KeepRecentTurns) return null;
        var plan = new VisualHistory { First = starts[0] };
        int rowLimit = pages * atlas.Rows;
        int chars = 0, tokens = 0, cells = 0;
        for (int turn = 0; turn < starts.Length - options.KeepRecentTurns; turn++)
        {
            for (int index = starts[turn]; index < starts[turn + 1]; index++)
            {
                token.ThrowIfCancellationRequested();
                var message = messages[index];
                if (!Canonical(message) || message.Role == Role.System || message.IsPartial ||
                    message.Attachments is { Length: > 0 } || message.ToolCalls?.Any(x => x.ThoughtSignature != null) == true)
                    return plan;
                if (message.Text.Length > VisualRenderer.MaximumCharacters ||
                    message.ToolCalls?.Sum(x => (long)x.Arguments.Length + x.Name.Length + x.Id.Length) > VisualRenderer.MaximumCharacters)
                    return plan;
                string body = Body(message);
                chars += body.Length;
                if (chars > VisualRenderer.MaximumCharacters || body.Length == 0) return plan;
                string tag = message.Role.ToString().ToLowerInvariant();
                int before = plan.Rows.Count;
                if (!VisualRenderer.Append(plan.Rows, $"<{tag}>", message.Role, atlas, rowLimit, token) ||
                    !VisualRenderer.Append(plan.Rows, body, null, atlas, rowLimit, token) ||
                    !VisualRenderer.Append(plan.Rows, $"</{tag}>", message.Role, atlas, rowLimit, token))
                    return plan;
                for (int row = before; row < plan.Rows.Count; row++) cells += plan.Rows[row].Cells;
                // Private reasoning is neither rendered nor counted as a saving.
                tokens = checked(tokens + counter.Count(message with { Reasoning = null }));
                plan.Sources.Add(new(message.Id, message.Role, body));
            }
            plan.Boundaries.Add(new(starts[turn + 1], plan.Rows.Count, tokens, turn + 1, cells));
        }
        return plan;
    }
}
