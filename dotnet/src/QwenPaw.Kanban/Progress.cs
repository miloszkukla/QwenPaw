using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Kanban;

public sealed partial class KanbanService
{
    private RunSnapshot? Local(KanbanCard card)
    {
        if (card.Column != KanbanColumn.InProgress ||
            card.LastAttempt is not { RunId: { } runId } attempt || !OwnedChat(card, attempt))
            return null;
        var state = _runtime.Find(attempt.ChatId)?.Snapshot;
        return state?.Info.Id == runId ? state : null;
    }

    public KanbanProgress Progress(string id)
    {
        var card = Get(id);
        if (card.Column != KanbanColumn.InProgress || card.LastAttempt is not { RunId: { } runId } attempt ||
            !OwnedChat(card, attempt))
            return new(card, card.Error ?? card.Column.ToString(), null, null, null);
        var live = Local(card);
        var info = live?.Info ?? _store.GetRun(runId);
        if (info?.ChatId != attempt.ChatId) return new(card, "Starting", null, null, null);
        var recent = _store.Messages(attempt.ChatId, runId, limit: 8).Select(row => row.Message).ToArray();
        var partial = live?.Partial ?? recent.FirstOrDefault(m => m.Role == Role.Assistant && m.IsPartial);
        var text = partial == null ? null : EvictionIndex.VisibleText(partial);
        var tool = live?.Approval?.Call.Name ?? recent.Select(m => m.ToolName ?? m.ToolCalls?.LastOrDefault()?.Name)
            .FirstOrDefault(name => name != null);
        return new(card, live?.Status ?? info.State.ToString(), text, live?.Approval, tool, live?.Revision ?? 0);
    }

    /// <summary>Observe one attempt. A later retry gets its own subscription.</summary>
    public async IAsyncEnumerable<KanbanProgress> WatchAsync(string id,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        KanbanProgress? previous = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Progress(id);
            if (previous != null && previous.Card.ChatId != current.Card.ChatId) yield break;
            if (previous == null || previous.Card.Revision != current.Card.Revision ||
                previous.Revision != current.Revision || previous.Partial != current.Partial ||
                previous.Status != current.Status || previous.Approval != current.Approval ||
                previous.ToolName != current.ToolName)
                yield return current;
            if (current.Card.Column != KanbanColumn.InProgress) yield break;
            previous = current;
            await Task.Delay(TimeSpan.FromMilliseconds(125), _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    public IReadOnlyDictionary<string, ToolApproval> Approvals()
    {
        var pending = new Dictionary<string, ToolApproval>(StringComparer.Ordinal);
        foreach (var card in List())
            if (Local(card)?.Approval is { } approval) pending.Add(card.Id, approval);
        return pending;
    }

    public bool Decide(string id, ToolApproval approval, bool approved)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return Access(cards =>
        {
            var card = cards[Find(cards, id)];
            return Local(card)?.Approval == approval && approval.AgentId == card.Assignee &&
                approval.ChatId == card.ChatId && approval.RunId == card.RunId && _tasks.Decide(approval, approved);
        });
    }

    /// <summary>Return only the selected board attempt's display messages. Private reasoning stays in the runtime.</summary>
    public IReadOnlyList<ChatMessage> Result(string id, string? taskId = null)
    {
        var card = Get(id);
        var attempt = taskId == null ? card.LastAttempt : card.Attempts.SingleOrDefault(a => a.TaskId == taskId)
            ?? throw new KeyNotFoundException("No matching attempt for this card.");
        if (attempt?.RunId is not { } runId || !OwnedChat(card, attempt) ||
            _store.GetRun(runId)?.ChatId != attempt.ChatId) return [];
        long after = 0;
        var messages = new List<ChatMessage>();
        while (true)
        {
            var rows = _store.Messages(attempt.ChatId, runId, after: after, oldestFirst: true, limit: 64);
            foreach (var row in rows)
            {
                var message = row.Message;
                if (message.Role is not (Role.Assistant or Role.Tool) || message.IsPartial) continue;
                messages.Add(message with
                {
                    Text = EvictionIndex.VisibleText(message),
                    Reasoning = null,
                    ToolCalls = message.ToolCalls?.Select(call => call with { ThoughtSignature = null }).ToArray()
                });
            }
            if (rows.Count < 64) return messages;
            after = rows[^1].Seq;
        }
    }
}
