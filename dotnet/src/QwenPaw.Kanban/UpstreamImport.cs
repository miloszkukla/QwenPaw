using System.Text.Json;

namespace QwenPaw.Kanban;

/// <summary>An immutable snapshot of a reviewed upstream issues.json file.</summary>
public sealed class KanbanImport
{
    internal KanbanImport(KanbanCard[] cards) => Cards = Array.AsReadOnly(cards);
    public IReadOnlyList<KanbanCard> Cards { get; }
}

public sealed partial class KanbanService
{
    /// <summary>Read the bundled Agent Kanban issue array. No file or session links are followed.</summary>
    public KanbanImport PreviewUpstream(string json) => ParseUpstream(json, _clock.GetUtcNow());

    public static KanbanImport ParseUpstream(string json, DateTimeOffset fallbackTime)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Missing or oversized board content.");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 12,
                AllowDuplicateProperties = false
            });
            var rows = document.RootElement;
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 2000)
                throw new InvalidDataException("Expected up to 2,000 upstream issues.");
            var ids = new HashSet<Guid>();
            var cards = new List<KanbanCard>();
            foreach (var row in rows.EnumerateArray())
            {
                if (!Guid.TryParseExact(Field(row, "id"), "D", out var id) || !ids.Add(id))
                    throw new InvalidDataException("Each upstream issue must have a unique ID.");
                var assigned = Field(row, "assignee")?.Trim();
                if (string.IsNullOrEmpty(assigned)) assigned = null;
                if (assigned is { Length: > 200 } || assigned?.Any(char.IsControl) == true)
                    throw new InvalidDataException("Invalid agent ID.");
                var column = Field(row, "status") switch
                {
                    null or "backlog" => KanbanColumn.Backlog,
                    "todo" or "in_progress" => assigned == null ? KanbanColumn.Backlog : KanbanColumn.Todo,
                    "review" => KanbanColumn.Review,
                    "done" => KanbanColumn.Done,
                    _ => throw new InvalidDataException("Unknown upstream Kanban column.")
                };
                var created = Timestamp(row, "created_at") ?? fallbackTime;
                var updated = Timestamp(row, "updated_at") ?? created;
                var title = Field(row, "title");
                cards.Add(new KanbanCard(id.ToString("D"), string.IsNullOrWhiteSpace(title) ? "Untitled" : Title(title),
                    Description(Field(row, "description") ?? ""), assigned, Language(Field(row, "language") ?? "zh"),
                    column, created, updated)
                {
                    Revision = 1,
                    QueuedAt = column == KanbanColumn.Todo ? updated : null,
                    Error = column == KanbanColumn.Todo ? "Imported card. Review and requeue before dispatch." : null
                });
            }
            return new(cards.ToArray());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or
            OverflowException or FormatException)
        {
            throw new InvalidDataException("Invalid upstream Kanban content.");
        }
    }

    /// <summary>Insert new cards from the exact preview. Existing cards and all task journals are preserved.</summary>
    public int Import(KanbanImport preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return Access(cards =>
        {
            var known = cards.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            int before = cards.Count;
            cards.AddRange(preview.Cards.Where(card => known.Add(card.Id)));
            return cards.Count - before;
        });
    }

    private static string? Field(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static DateTimeOffset? Timestamp(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value)) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(value.GetDouble() * 1000)));
    }
}
