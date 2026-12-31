using QwenPaw.Core;
using QwenPaw.Decisions;

namespace QwenPaw.Scroll;

public sealed partial class ScrollContextManager
{
    public DecisionClient? DecisionModel { get; init; }
    public Action<DecisionSelection>? SelectionCompleted { get; set; }

    private async Task<bool> SelectPreviewsAsync(List<HistoryRow> rows, List<ChatMessage> tail, int active,
        HashSet<long> protectedResults, CancellationToken token)
    {
        var client = DecisionModel!;
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Count; i++)
        {
            var (seq, raw) = rows[i];
            if (raw is not { Role: Role.Tool, ToolCallId: { Length: > 0 } id, ContextTag: null } ||
                raw.Text != tail[i].Text || protectedResults.Contains(seq) ||
                i >= active && seq > State.AcknowledgedThrough || State.DecisionLimits.ContainsKey(seq)) continue;
            references[id] = Pointer(raw, seq);
            indexes[id] = i;
        }
        if (references.Count == 0) return false;
        var selection = await client.SelectAsync(tail, references, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        SelectionCompleted?.Invoke(selection);
        if (selection.Status != DecisionStatus.Completed) return false;
        bool changed = false;
        foreach (var choice in selection.Previews)
        {
            token.ThrowIfCancellationRequested();
            if (!indexes.TryGetValue(choice.CallId, out int i) || references[choice.CallId] != choice.SourceReference ||
                tail[i].Id != choice.MessageId) continue;
            var (seq, raw) = rows[i];
            var committed = _store.Rows(_chat.Id, seq, seq);
            if (committed.Count != 1 || committed[0].Message.Id != raw.Id || committed[0].Message.Text != raw.Text ||
                committed[0].Message.ToolCallId != choice.CallId) continue;
            var candidate = tail[i] with { Text = choice.Text, ContextTag = "decision_compacted" };
            if (Count(candidate) >= Count(tail[i])) continue;
            // Keep only the length. Reconstruct the excerpt and pointer from the original durable row.
            State.DecisionLimits[seq] = client.Options.PreviewChars;
            tail[i] = candidate;
            changed = true;
        }
        return changed;
    }
}
