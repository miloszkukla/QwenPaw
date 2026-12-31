using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Kanban;
using QwenPaw.Loops;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

internal sealed partial class ApplicationInventory
{
    private const string Board = "kanban:board:v1";
    private static readonly JsonSerializerOptions Settings = new(Transfer.Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private sealed record LoopSlot(LoopSession Session, string? Runner = null, DateTimeOffset? ActiveSince = null);
    private sealed record LoopJournal(string Owner, LoopSlot[] Entries);

    private void ValidateLoops(PawStore store, ChatSpec chat, string value, bool restrict)
    {
        var journal = JsonSerializer.Deserialize<LoopJournal>(value, Settings);
        if (journal == null || journal.Entries.Any(e => e?.Session == null ||
            e.Session.ChatId != chat.Id || e.Session.AgentId != chat.AgentId ||
            string.IsNullOrWhiteSpace(e.Session.Objective) || e.Session.Budget.MaxIterations is < 1 or > 500 ||
            e.Session.Iterations < 0 || e.Session.TokensUsed < 0 || e.Session.ToolCalls < 0 ||
            e.Session.Stories.Any(story => story?.Story == null)) ||
            journal.Entries.Select(e => e.Session.Id).Distinct().Count() != journal.Entries.Length)
            throw new InvalidDataException("Invalid loop ownership or session state.");
        if (journal.Entries.Any(e => e.Runner != null || e.ActiveSince != null ||
            e.Session.Phase is LoopPhase.Working or LoopPhase.Verifying or LoopPhase.Planning))
            throw new InvalidOperationException("Stop or recover active loop sessions before transfer.");

        var service = new LoopService(store);
        var sessions = service.List(chat.Id);
        if (sessions.Count != journal.Entries.Length)
            throw new InvalidDataException("Loop journal is bound to a different conversation.");
        foreach (var session in sessions)
            if (restrict && session.Phase == LoopPhase.Ready) service.Pause(chat.Id, session.Id);
        Loops += sessions.Count;
    }

    private void ValidateBoard(PawStore store, string value, HashSet<string> agents, bool restrict, bool subset,
        CancellationToken token)
    {
        var cards = JsonSerializer.Deserialize<KanbanCard[]>(value, Settings)
            ?? throw new InvalidDataException("Missing Kanban board.");
        var ids = new HashSet<Guid>();
        var saved = new List<KanbanCard>();
        foreach (var original in cards)
        {
            token.ThrowIfCancellationRequested();
            if (original == null || !Guid.TryParseExact(original.Id, "D", out var id) || !ids.Add(id) ||
                string.IsNullOrWhiteSpace(original.Title) || original.Title.Length > 240 ||
                original.Title.Any(char.IsControl) || original.Description.Length > 32000 ||
                original.Revision is < 1 or long.MaxValue || original.Attempts.Any(a => a == null))
                throw new InvalidDataException("Invalid Kanban card.");
            if (subset && (original.Assignee == null || !agents.Contains(original.Assignee) ||
                original.Attempts.Any(a => !agents.Contains(a.AgentId)))) continue;
            var card = original;
            foreach (var attempt in card.Attempts)
            {
                if (!agents.Contains(attempt.AgentId) ||
                    attempt.SessionId != $"pawapp:agent-kanban:{card.Id}:{attempt.ChatId}")
                    throw new InvalidDataException("Unexpected Kanban attempt owner.");
                var chat = store.GetChat(attempt.ChatId);
                if (chat == null && attempt.RunId == null && attempt.State == TaskState.Failed) continue;
                if (chat is not { Channel: "kanban", Source: "agent-kanban", UserId: "local" } ||
                    chat.AgentId != attempt.AgentId || chat.SessionId != attempt.SessionId ||
                    attempt.RunId is { } run && store.GetRun(run)?.ChatId != chat.Id)
                    throw new InvalidDataException("Kanban attempt points outside its own conversation.");
            }

            // The inbox and conversation databases have already rejected active work. A completed
            // attempt can still appear in progress if its owner closed before refreshing the board.
            if (card.Column == KanbanColumn.InProgress)
            {
                if (card.LastAttempt is not { } last || last.AgentId != card.Assignee)
                    throw new InvalidDataException("Missing Kanban attempt.");
                var run = last.RunId == null ? null : store.GetRun(last.RunId);
                var state = run?.State switch
                {
                    RunState.Completed => TaskState.Completed,
                    RunState.Cancelled => TaskState.Cancelled,
                    _ => TaskState.Failed
                };
                card = card with
                {
                    Column = state == TaskState.Completed ? KanbanColumn.Review : KanbanColumn.Backlog,
                    Attempts = [.. card.Attempts[..^1], last with { State = state, FinishedAt = run?.EndedAt }],
                    Error = state == TaskState.Failed ? "Interrupted before transfer. Review prior work." : null
                };
            }
            if (card.Attempts.Any(a => a.State == TaskState.Running))
                throw new InvalidDataException("Unexpected active Kanban attempt.");
            if (card.Assignee != null && !agents.Contains(card.Assignee))
                card = card with { Assignee = null, Column = KanbanColumn.Backlog, DueAt = null, QueuedAt = null };
            if (card.Column == KanbanColumn.Todo)
            {
                if (string.IsNullOrWhiteSpace(card.Assignee)) throw new InvalidDataException("Unassigned queued card.");
                if (restrict || subset) card = card with { Error = "Restored card. Review and requeue before dispatch." };
            }
            saved.Add(card == original ? card : card with { Revision = card.Revision + 1 });
        }
        store.SetSetting(Board, JsonSerializer.Serialize(saved, Settings));
        KanbanCards = saved.Count;
    }
}
