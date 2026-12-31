using QwenPaw.Core;

namespace QwenPaw.Kanban;

public sealed partial class KanbanService
{
    private static string Title(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 240 || title.Any(char.IsControl))
            throw new ArgumentException("Provide a one-line title of up to 240 characters.");
        return title.Trim();
    }

    private static string Description(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        if (description.Length > 32000) throw new ArgumentException("Description exceeds 32,000 characters.");
        return description;
    }

    private static string Language(string language) => language is "zh" or "zh-CN" or "zh-TW" ? "zh" : "en";

    private string? Assignee(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _store.Agents().Any(agent => agent.Id == id) ? id : throw new KeyNotFoundException("Unknown agent.");
    }

    public KanbanCard Create(string title, string description = "", string? assignee = null,
        DateTimeOffset? dueAt = null, string language = "en") => Access(cards =>
    {
        var assigned = Assignee(assignee);
        if (dueAt != null && assigned == null)
            throw new InvalidOperationException("Assign an agent before scheduling work.");
        var now = _clock.GetUtcNow();
        var column = assigned == null ? KanbanColumn.Backlog : KanbanColumn.Todo;
        var card = new KanbanCard(Guid.NewGuid().ToString("D"), Title(title), Description(description), assigned,
            Language(language), column, now, now, dueAt?.ToUniversalTime())
        {
            Revision = 1,
            QueuedAt = assigned == null ? null : now
        };
        cards.Add(card);
        return card;
    });

    private static void RequireEditable(KanbanCard card)
    {
        if (card.Column is not (KanbanColumn.Backlog or KanbanColumn.Todo))
            throw new InvalidOperationException("Move this card back to planning before changing the assignment.");
    }

    public KanbanCard Edit(string id, string title, string description, string? language = null, long? expectedRevision = null) =>
        Change(id, expectedRevision, card =>
        {
            RequireEditable(card);
            return card with
            {
                Title = Title(title),
                Description = Description(description),
                Language = language == null ? card.Language : Language(language)
            };
        });

    public KanbanCard Assign(string id, string? agentId, long? expectedRevision = null) =>
        Change(id, expectedRevision, card =>
        {
            RequireEditable(card);
            var agent = Assignee(agentId);
            if (agent == null) return ToBacklog(card with { Assignee = null });
            if (card.Assignee == agent && card.Column == KanbanColumn.Todo) return card;
            return ToQueue(card with { Assignee = agent });
        });

    public KanbanCard Schedule(string id, DateTimeOffset? dueAt, long? expectedRevision = null) =>
        Change(id, expectedRevision, card =>
        {
            RequireEditable(card);
            var updated = card with { DueAt = dueAt?.ToUniversalTime() };
            return card.Column == KanbanColumn.Backlog ? ToQueue(updated) : updated;
        });

    public KanbanCard Move(string id, KanbanColumn column, long? expectedRevision = null) =>
        Change(id, expectedRevision, card =>
        {
            if (card.Column == column && (card.Error == null || column != KanbanColumn.Todo)) return card;
            return column switch
            {
                KanbanColumn.Backlog => ToBacklog(card),
                KanbanColumn.Todo => ToQueue(card),
                KanbanColumn.Review when card.Column == KanbanColumn.Done => card with { Column = column },
                KanbanColumn.Done when card.Column == KanbanColumn.Review => card with { Column = column },
                _ => throw new InvalidOperationException("Run the assigned task and review its result before completing it.")
            };
        });

    private static KanbanCard ToBacklog(KanbanCard card) =>
        card with { Column = KanbanColumn.Backlog, QueuedAt = null, DueAt = null, Error = null };

    private KanbanCard ToQueue(KanbanCard card)
    {
        if (Assignee(card.Assignee) == null) throw new InvalidOperationException("Select an agent before queueing work.");
        return card with { Column = KanbanColumn.Todo, QueuedAt = _clock.GetUtcNow(), Error = null };
    }

    public void Delete(string id, long? expectedRevision = null) => Access(cards =>
    {
        int index = Find(cards, id, expectedRevision);
        var card = cards[index];
        if (card.Column == KanbanColumn.InProgress)
            throw new InvalidOperationException("Stop the task before deleting this card.");
        foreach (var attempt in card.Attempts)
        {
            // Preserve a conversation that somebody subsequently used outside the board.
            if (!OwnedChat(card, attempt) || _store.Runs(attempt.ChatId).Any(r => r.Id != attempt.RunId)) continue;
            if (_runtime.Find(attempt.ChatId) != null)
                throw new InvalidOperationException("Wait for the task to finish stopping.");
            _store.DeleteChat(attempt.ChatId);
        }
        cards.RemoveAt(index);
        return true;
    });

    private static string SessionId(string cardId, string chatId) => $"pawapp:{Source}:{cardId}:{chatId}";

    private bool OwnedChat(KanbanCard card, KanbanAttempt run) =>
        _store.GetChat(run.ChatId) is { Source: Source, Channel: Channel, UserId: "local" } chat &&
        chat.AgentId == run.AgentId && chat.SessionId == run.SessionId && run.SessionId == SessionId(card.Id, run.ChatId);
}
