using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Kanban;

public sealed partial class KanbanService
{
    private const string BoardKey = "kanban:board:v1";
    private const string Source = "agent-kanban";
    private const string Channel = "kanban";
    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly BackgroundTasks _tasks;
    private readonly TimeProvider _clock;

    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public KanbanService(PawStore store, PawRuntime runtime, BackgroundTasks tasks, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _clock = clock ?? TimeProvider.System;
    }

    private T Access<T>(Func<List<KanbanCard>, T> action)
    {
        // Serialize read-modify-write across desktop and CLI processes. No provider work is awaited here.
        using var gate = new Mutex(false, "QwenPaw.Kanban.Board.v1",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("Kanban board is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var json = _store.Setting(BoardKey);
            var cards = json == null ? [] : JsonSerializer.Deserialize<List<KanbanCard>>(json, Json)
                ?? throw new InvalidDataException("Invalid Kanban board.");
            var before = cards.ToArray();
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                if (card == null || !Guid.TryParseExact(card.Id, "D", out _) ||
                    card.Column is KanbanColumn.Todo or KanbanColumn.InProgress && string.IsNullOrWhiteSpace(card.Assignee))
                    throw new InvalidDataException("Invalid Kanban card.");
                if (card.Column == KanbanColumn.InProgress) cards[i] = Reconcile(card);
            }
            var value = action(cards);
            if (!before.SequenceEqual(cards)) Save(cards);
            return value;
        }
        finally { gate.ReleaseMutex(); }
    }

    private void Save(List<KanbanCard> cards) =>
        _store.SetSetting(BoardKey, JsonSerializer.Serialize(cards, Json));

    private static int Find(List<KanbanCard> cards, string id, long? expectedRevision = null)
    {
        int index = cards.FindIndex(c => c.Id == id);
        if (index < 0) throw new KeyNotFoundException("Kanban card not found.");
        if (expectedRevision != null && cards[index].Revision != expectedRevision)
            throw new InvalidOperationException("The card changed. Review its current state.");
        return index;
    }

    private KanbanCard Changed(KanbanCard card) =>
        card with { Revision = checked(card.Revision + 1), UpdatedAt = _clock.GetUtcNow() };

    private KanbanCard Change(string id, long? expectedRevision, Func<KanbanCard, KanbanCard> update) =>
        Access(cards =>
        {
            int index = Find(cards, id, expectedRevision);
            var current = cards[index];
            if (current.Column == KanbanColumn.InProgress)
                throw new InvalidOperationException("Stop the running task before editing this card.");
            var updated = update(current);
            return cards[index] = updated == current ? current : Changed(updated);
        });

    private static KanbanCard[] Queue(IEnumerable<KanbanCard> cards) =>
        cards.Where(c => c.Column == KanbanColumn.Todo).OrderBy(c => c.QueuedAt ?? c.CreatedAt).ToArray();

    public KanbanCard Get(string id) => Access(cards => cards[Find(cards, id)]);

    public IReadOnlyList<KanbanCard> List() => Access(cards => cards.ToArray());

    public IReadOnlyDictionary<KanbanColumn, IReadOnlyList<KanbanCard>> Columns()
    {
        var cards = List();
        return Enum.GetValues<KanbanColumn>().ToDictionary(c => c, c =>
            (IReadOnlyList<KanbanCard>)(c == KanbanColumn.Todo ? Queue(cards) :
                cards.Where(card => card.Column == c).ToArray()));
    }

    public IReadOnlyList<AgentLane> Agents()
    {
        var cards = List();
        var agents = _store.Agents().ToDictionary(a => a.Id, StringComparer.Ordinal);
        return agents.Keys.Concat(cards.Select(c => c.Assignee)).Append(null).Distinct(StringComparer.Ordinal)
            .Select(id =>
            {
                var agent = id == null ? null : agents.GetValueOrDefault(id);
                var assigned = cards.Where(c => c.Assignee == id).ToArray();
                return new AgentLane(id, agent?.Name ?? id ?? "Unassigned", agent != null,
                    assigned.FirstOrDefault(c => c.Column == KanbanColumn.InProgress), Queue(assigned), assigned);
            }).ToArray();
    }
}
