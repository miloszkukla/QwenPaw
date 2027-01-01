using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime;

public static class ConversationContext
{
    // Preserve adjacency checks in Build. This partial row never enters a model request.
    private static readonly ChatMessage RejectedGroup = new(Role.System, "", IsPartial: true);

    public static IReadOnlyList<ChatMessage> Recent(IEnumerable<HistoryRow> newestFirst, string instructions,
        string context, int characterBudget, CancellationToken token)
    {
        // A tools-off chat may still have years of raw history. Stop as soon
        // as a previous complete turn can no longer fit in the requested suffix.
        var tail = new List<ChatMessage>();
        long remaining = characterBudget - instructions.Length - context.Length;
        bool haveRequest = false;
        foreach (var row in TranscriptToolGroup.Project(newestFirst, token, newestFirst: true))
        {
            token.ThrowIfCancellationRequested();
            if (row == null)
            {
                if (tail.Count > 0 && !ReferenceEquals(tail[^1], RejectedGroup)) tail.Add(RejectedGroup);
                continue;
            }
            var message = ScrollContextManager.WithoutLongResult(row.Message);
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
        if (history.Any(message => message.TranscriptGroup != null))
            history = TranscriptToolGroup.Project(history.Select((message, index) => new HistoryRow(index + 1, message)))
                .Select(row => row?.Message ?? RejectedGroup).ToArray();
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
            var expected = new Dictionary<string, string>(StringComparer.Ordinal);
            if (message.Role != Role.Assistant || calls.Any(c => c == null || string.IsNullOrWhiteSpace(c.Id) ||
                string.IsNullOrWhiteSpace(c.Name) || !expected.TryAdd(c.Id, c.Name))) continue;
            var end = index + 1;
            while (end < history.Count && history[end] is { Role: Role.Tool, IsPartial: false } tool
                && tool.ToolCallId is { } id && expected.Remove(id, out var name)
                && (string.IsNullOrEmpty(tool.ToolName) || tool.ToolName == name)) end++;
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
