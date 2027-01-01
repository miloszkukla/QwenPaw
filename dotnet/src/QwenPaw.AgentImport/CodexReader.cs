using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.AgentImport;

internal static class CodexReader
{
    private const int MaxFiles = 10_000;
    private const int MaxItems = 20_000;
    private static readonly Regex FileId = new(
        @"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed record Item(string Kind, string? Id, DateTimeOffset? At, string? Text);
    private sealed record Segment(string Id, string Path, bool Archived, bool Excluded,
        DateTimeOffset? Created, DateTimeOffset? Updated, List<Item> Items);

    internal static void Read(ImportScan scan)
    {
        var excluded = CodexAutomations.Read(scan);
        var files = scan.Home.Files("sessions", ".jsonl", 8)
            .Concat(scan.Home.Files("archived_sessions", ".jsonl", 8))
            .OrderByDescending(file => file.Modified).ThenBy(file => file.Path, StringComparer.Ordinal);
        var segments = new List<Segment>();
        int count = 0;
        foreach (var file in files)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (++count > MaxFiles)
            {
                scan.Warn("Codex rollout file limit reached.");
                break;
            }
            if (ReadSegment(scan, file.Path, excluded) is not { } part)
                continue;
            if (part.Excluded)
                excluded.Add(part.Id);
            else
                segments.Add(part);
        }

        var threads = segments.Where(s => !excluded.Contains(s.Id)).ToLookup(s => s.Id);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (scan.Home.Exists("session_index.jsonl"))
        {
            foreach (var row in scan.Home.JsonLines("session_index.jsonl").Take(MaxFiles))
                if (Text(row, "id") is { } id && threads.Contains(id) &&
                    Text(row, "thread_name") is { } name && Title(name) is { Length: > 0 } title)
                    names[id] = title;
        }
        foreach (var thread in threads.OrderByDescending(g => g.Max(s => s.Updated)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            scan.Token.ThrowIfCancellationRequested();
            Stitch(scan, thread, names.GetValueOrDefault(thread.Key));
        }
    }

    private static Segment? ReadSegment(ImportScan scan, string path, HashSet<string> excluded)
    {
        string? id = null;
        bool skip = false;
        DateTimeOffset? created = null, updated = null;
        var items = new List<Item>();
        foreach (var row in scan.Home.JsonLines(path))
        {
            DateTimeOffset? at = Date(row);
            created ??= at;
            updated = at ?? updated;
            if (Field(row, "payload") is not { ValueKind: JsonValueKind.Object } payload)
                continue;
            var type = Text(row, "type");
            if (type == "session_meta")
            {
                if (id is null)
                {
                    id = Text(payload, "id") ?? Text(payload, "session_id") ??
                        FileId.Match(Path.GetFileName(path)).Value;
                    created = Date(payload) ?? created;
                    if (!ValidId(id) || excluded.Contains(id))
                        return null;
                }
                if (NonRoot(payload))
                {
                    skip = true;
                    break;
                }
            }
            else if (ReadItem(type, payload, at) is { } item)
            {
                if (items.Count >= MaxItems)
                {
                    scan.Warn("Skipped a Codex conversation exceeding the item limit.");
                    skip = true;
                    break;
                }
                items.Add(item);
            }
        }
        id ??= FileId.Match(Path.GetFileName(path)).Value;
        return ValidId(id) ? new(id, path, path.StartsWith("archived_sessions/", StringComparison.Ordinal),
            skip, created, updated ?? created, items) : null;
    }

    private static void Stitch(ImportScan scan, IGrouping<string, Segment> thread, string? title)
    {
        var messages = new List<Dialogue>();
        var seen = new HashSet<Item>();
        int tools = 0;
        foreach (var segment in thread.OrderBy(s => s.Created).ThenBy(s => s.Path, StringComparer.Ordinal))
        {
            foreach (var item in segment.Items)
            {
                // Older rollouts lack IDs. Match copied visible text and time in that case.
                var key = item.Id is null ? item : item with { At = null, Text = null };
                if (!seen.Add(key))
                    continue;
                if (seen.Count > MaxItems)
                {
                    scan.Warn("Skipped a Codex conversation exceeding the item limit.");
                    return;
                }
                if (item.Text is null)
                    tools++;
                else
                    messages.Add(new(item.Kind == "user" ? Role.User : Role.Assistant, item.Text, item.At));
            }
        }
        if (messages.Count == 0)
            return;
        bool archived = thread.All(s => s.Archived);
        if (!archived && thread.Any(s => s.Archived))
            scan.Warn("Codex has both active and archived copies of a conversation.");
        title ??= Title(messages.FirstOrDefault(m => m.Role == Role.User)?.Text ?? "");
        if (title.Length == 0)
            title = $"Codex {thread.Key[..Math.Min(8, thread.Key.Length)]}";
        scan.Add(new Conversation(thread.Key, title, [.. messages], thread.Min(s => s.Created),
            thread.Max(s => s.Updated), archived, tools));
    }

    private static Item? ReadItem(string? type, JsonElement payload, DateTimeOffset? at)
    {
        if (type == "event_msg" && Text(payload, "type") == "item_completed")
            payload = Field(payload, "item");
        var kind = Text(payload, "type");
        if (type == "response_item")
        {
            // Never read model context, arguments, or tool results into a dialogue.
            if (kind is not ("function_call" or "custom_tool_call" or "local_shell_call" or
                "computer_call" or "web_search_call" or "function_call_output" or
                "custom_tool_call_output" or "local_shell_call_output" or "computer_call_output"))
                return null;
            return new(kind, ItemId(payload), at, null);
        }
        if (type != "event_msg")
            return null;
        var role = kind switch
        {
            "user_message" or "UserMessage" => "user",
            "agent_message" or "AgentMessage" => "assistant",
            _ => null
        };
        if (role is null)
            return null;
        var text = Text(payload, "message") ?? Text(payload, "text") ??
            Text(payload, "output") ?? Text(payload, "content");
        if (text is null && Field(payload, "content") is { ValueKind: JsonValueKind.Array } blocks)
            text = string.Join('\n', blocks.EnumerateArray().Select(b => b.ValueKind == JsonValueKind.String
                ? b.GetString() : Text(b, "text") ?? Text(b, "output_text")).Where(t => t is not null));
        return string.IsNullOrWhiteSpace(text) ? null : new(role, ItemId(payload), at, text);
    }

    private static string? ItemId(JsonElement payload)
    {
        var id = Text(payload, "call_id") ?? Text(payload, "id");
        return ValidId(id) ? id : null;
    }

    private static bool NonRoot(JsonElement metadata)
    {
        var source = Field(metadata, "source");
        var thread = Field(metadata, "thread_source");
        if (thread.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            thread = Field(metadata, "threadSource");
        return Labels(source).Any(label => label.StartsWith("subagent", StringComparison.Ordinal) ||
                label.StartsWith("internal", StringComparison.Ordinal) ||
                label is "automation" or "memoryconsolidation") ||
            Labels(thread).Any(label => label is "subagent" or "memoryconsolidation" or "automation" or "internal");
    }

    private static IEnumerable<string> Labels(JsonElement value)
    {
        static string Normalize(string s) => s.Replace("_", "").ToLowerInvariant();
        if (value.ValueKind == JsonValueKind.String)
            yield return Normalize(value.GetString()!);
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                var label = Normalize(property.Name);
                if (label == "other")
                {
                    foreach (var nested in Labels(property.Value))
                        yield return nested;
                }
                else
                    yield return label;
            }
        }
    }

    internal static string Title(string value)
    {
        var head = ImportScan.Short(value, 800);
        var words = string.Join(' ', new string(head.Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ImportScan.Short(words, 200).TrimEnd();
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 512 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static DateTimeOffset? Date(JsonElement obj) =>
        Field(obj, "timestamp") is { ValueKind: JsonValueKind.String } value &&
        value.TryGetDateTimeOffset(out var timestamp) ? timestamp : null;
}
