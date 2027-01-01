using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime;

public static class ConversationContext
{
    public static IReadOnlyList<ChatMessage> Recent(IEnumerable<HistoryRow> newestFirst, string instructions,
        string context, int characterBudget, CancellationToken token)
    {
        // A tools-off chat may still have years of raw history. Stop as soon
        // as a previous complete turn can no longer fit in the requested suffix.
        var tail = new List<ChatMessage>();
        long remaining = characterBudget - instructions.Length - context.Length;
        bool haveRequest = false;
        foreach (var (_, raw) in newestFirst)
        {
            token.ThrowIfCancellationRequested();
            var message = ScrollContextManager.WithoutLongResult(raw);
            if (message.IsPartial || message.Role == Role.System || message.ContextTag == "scroll_memory") continue;
            remaining -= 8 + (long)message.Text.Length + (message.Reasoning?.Length ?? 0) +
                (message.ToolCalls?.Sum(c => (long)c.Arguments.Length) ?? 0) +
                (message.Attachments?.Sum(a => (long)a.DataBase64.Length) ?? 0);
            if (remaining < 0 && haveRequest) break;
            tail.Add(message);
            haveRequest |= message.IsRequest;
        }
        tail.Reverse();
        return Build(tail, instructions, context, characterBudget);
    }

    // Keep turns whole. In particular, never replay a tool call without all its results
    // after a process was stopped, a user cancelled a request or a chat was forked.
    public static IReadOnlyList<ChatMessage> Build(IReadOnlyList<ChatMessage> history,
        string instructions, string context, int characterBudget = 96_000)
    {
        var prompt = string.Join("\n\n", new[] { instructions.Trim(), context.Trim() }
            .Where(s => s.Length > 0));
        List<ChatMessage> result = [];
        if (prompt.Length > 0) result.Add(new(Role.System, prompt));
        var turns = new List<List<ChatMessage>>();
        for (var index = 0; index < history.Count; index++)
        {
            var message = history[index];
            if (message.IsPartial || message.Role == Role.System || message.ContextTag == "scroll_memory") continue;
            if (message.IsRequest) turns.Add([]);
            if (turns.Count == 0 || message.Role == Role.Tool) continue;
            if (message.ToolCalls is not { Length: > 0 } calls)
            {
                turns[^1].Add(message);
                continue;
            }
            var expected = calls.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var end = index + 1;
            while (end < history.Count && history[end] is { Role: Role.Tool, IsPartial: false } tool
                && tool.ToolCallId is { } id && expected.Remove(id)) end++;
            if (expected.Count != 0 || end - index != calls.Length + 1) continue;
            for (; index < end; index++) turns[^1].Add(ScrollContextManager.WithoutLongResult(history[index]));
            index--;
        }

        var first = turns.Count;
        var remaining = characterBudget - prompt.Length;
        while (first > 0)
        {
            var size = turns[first - 1].Sum(m => (long)m.Text.Length +
                (m.ToolCalls?.Sum(c => c.Arguments.Length) ?? 0) +
                (m.Attachments?.Sum(a => a.DataBase64.Length) ?? 0));
            if (first < turns.Count && size > remaining) break;
            first--;
            remaining -= (int)Math.Min(int.MaxValue, size);
        }
        for (var i = first; i < turns.Count; i++) result.AddRange(turns[i]);
        return result;
    }
}
