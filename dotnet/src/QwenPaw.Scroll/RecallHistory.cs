using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed record RecallQuery(string Op, long? Lo = null, long? Hi = null, string? Query = null,
    string? ToolCallId = null, int K = 10, string? Cursor = null, string? SessionId = null,
    string? AgentId = null, bool AllAgents = false, string? Kind = null, string? CreatedOn = null,
    string? CreatedFrom = null, string? CreatedTo = null, string? Start = null, string? End = null,
    bool Inclusive = false, long? Seq = null);

public sealed record RecallPage(string Text, string? NextCursor = null, Attachment[]? Attachments = null)
{
    public override string ToString() => NextCursor is null ? Text : $"{Text}\nnext_cursor={NextCursor}";
}

/// <summary>Scoped, read-only access to durable turns. No model-provided SQL or executable code.</summary>
public sealed partial class RecallHistory(IPawStore store, ChatSpec current, ScrollOptions options)
{
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly ConcurrentDictionary<string, byte> _requested = new();

    public static ToolDefinition Definition { get; } = new("recall_history",
        "Read verbatim history. expand: lo..hi in this chat. search: words (AND, OR), optional dates, k matches with complete user turns. " +
        "recall_tool: exact tool_call_id. days_between: ISO dates. Continue using the same parameters and returned cursor. " +
        "Do not repeat a page. Search excludes the current turn. Use sessions to find past conversations.",
        """
        {"type":"object","properties":{
          "op":{"type":"string","enum":["expand","search","recall_tool","days_between","sessions"]},
          "lo":{"type":"integer"},"hi":{"type":"integer"},"seq":{"type":"integer"},"query":{"type":"string"},
          "tool_call_id":{"type":"string"},"k":{"type":"integer"},"cursor":{"type":"string"},
          "session_id":{"type":"string"},"agent_id":{"type":"string"},"all_agents":{"type":"boolean"},
          "kind":{"type":"string"},"created_on":{"type":"string"},"created_from":{"type":"string"},
          "created_to":{"type":"string"},"start":{"type":"string"},"end":{"type":"string"},"inclusive":{"type":"boolean"}
        },"required":["op"],"additionalProperties":false}
        """);

    public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken token = default)
    {
        ChatMessage Reply(string text, bool error = false, Attachment[]? media = null) =>
            new(Role.Tool, text, ToolCallId: call.Id, ToolName: Definition.Name, Attachments: media, IsError: error);
        string? claim = null;
        try
        {
            var query = JsonSerializer.Deserialize<RecallQuery>(call.Arguments, Wire)
                ?? throw new ArgumentException("Provide recall arguments.");
            claim = JsonSerializer.Serialize(query);
            if (!_requested.TryAdd(claim, 0))
                return Task.FromResult(Reply("This recall page was already requested. Use next_cursor or refine the query.", true));
            var page = Read(query, token);
            return Task.FromResult(Reply(page.ToString(), media: page.Attachments));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or InvalidDataException
            or UnauthorizedAccessException or KeyNotFoundException)
        {
            if (claim != null) _requested.TryRemove(claim, out _);
            return Task.FromResult(Reply("RECALL FAILED — " + ex.Message, true));
        }
    }

    private IEnumerable<ChatSpec> Scope(RecallQuery query)
    {
        // A remote participant can never search another participant's chat. A local
        // operator must explicitly enable wider agent access before requesting it.
        bool local = current.UserId == "local" && current.Channel == "console";
        bool wider = query.AllAgents || query.AgentId != null && query.AgentId != current.AgentId;
        if (wider && (!local || !options.AllowCrossAgentRecall))
            throw new UnauthorizedAccessException("Cross-agent recall is disabled.");
        IEnumerable<ChatSpec> chats;
        if (!local) chats = [current];
        else
        {
            IEnumerable<string> ids = query.AgentId != null ? [query.AgentId]
                : query.AllAgents ? store.Agents().Select(a => a.Id) : [current.AgentId];
            chats = ids.SelectMany(id => store.Chats(id, includeArchived: true))
                .Where(c => c.UserId == current.UserId && c.Channel == current.Channel);
        }
        if (query.SessionId != null) chats = chats.Where(c => c.SessionId == query.SessionId);
        return chats.OrderByDescending(c => c.Id == current.Id).ThenByDescending(c => c.UpdatedAt);
    }

    public RecallPage Read(RecallQuery query, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (query.K is < 1 or > 100) throw new ArgumentException("k must be from 1 to 100.");
        if (query.Op == "days_between")
        {
            if (query.Cursor != null) throw new ArgumentException("days_between does not paginate.");
            var delta = ParseDate(query.End).DayNumber - ParseDate(query.Start).DayNumber;
            if (query.Inclusive) delta += delta >= 0 ? 1 : -1;
            return new($"days_between({query.Start}, {query.End}, inclusive={query.Inclusive}) = {delta}");
        }
        var result = new StringBuilder();
        Attachment[]? media = null;
        switch (query.Op)
        {
            case "sessions":
                foreach (var chat in Scope(query).Take(query.K))
                    result.AppendLine($"{chat.UpdatedAt:O} agent_id={chat.AgentId} session_id={chat.SessionId} {chat.Name}");
                break;
            case "expand":
                var lo = query.Lo ?? query.Seq;
                var hi = query.Hi ?? query.Seq ?? lo;
                if (lo is null or <= 0 || hi is null || hi < lo)
                    throw new ArgumentException("Supply positive lo and hi in ascending order.");
                var targets = query.SessionId == null && !query.AllAgents && query.AgentId == null
                    ? [current] : Scope(query).ToArray();
                foreach (var chat in targets)
                    foreach (var row in store.Rows(chat.Id, lo.Value, hi.Value))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!row.Message.IsPartial) WriteRow(result, chat, row);
                    }
                break;
            case "recall_tool":
                if (string.IsNullOrWhiteSpace(query.ToolCallId))
                    throw new ArgumentException("Supply tool_call_id.");
                foreach (var chat in Scope(query))
                {
                    token.ThrowIfCancellationRequested();
                    var rows = store.Rows(chat.Id);
                    var output = rows.LastOrDefault(r => r.Message.Role == Role.Tool &&
                        r.Message.ToolCallId == query.ToolCallId && (query.Seq == null || r.Seq == query.Seq));
                    if (output == null) continue;
                    var input = rows.LastOrDefault(r => r.Seq < output.Seq &&
                        r.Message.ToolCalls?.Any(c => c.Id == query.ToolCallId) == true);
                    if (input != null) WriteRow(result, chat, input);
                    WriteRow(result, chat, output);
                    if (query.Cursor == null) media = output.Message.Attachments;
                    break;
                }
                break;
            case "search":
                Search(query, result, token);
                break;
            default:
                throw new ArgumentException("Expected expand, search, recall_tool, days_between or sessions.");
        }
        var data = result.Length == 0 ? "No recorded history matched this request." : result.ToString();
        return Page(data, query, media);
    }

    private void Search(RecallQuery query, StringBuilder result, CancellationToken token)
    {
        if (query.CreatedOn != null && (query.CreatedFrom != null || query.CreatedTo != null))
            throw new ArgumentException("Use created_on or a range.");
        var from = (query.CreatedOn ?? query.CreatedFrom) is { } start ? ParseDate(start) : DateOnly.MinValue;
        var to = (query.CreatedOn ?? query.CreatedTo) is { } end ? ParseDate(end) : DateOnly.MaxValue;
        if (from > to) throw new ArgumentException("Date range is reversed.");
        if (query.Query?.Length > 2000) throw new ArgumentException("Search query is too long.");
        var groups = Regex.Split(query.Query?.Trim() ?? "", @"\s+OR\s+", RegexOptions.IgnoreCase)
            .Select(g => g.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(g => g.Length > 0).ToArray();
        if (groups.Length == 0 && from == DateOnly.MinValue && to == DateOnly.MaxValue)
            throw new ArgumentException("Provide keywords or a date filter.");
        if (query.Kind is not (null or "model_turn" or "context_msg" or "tool_result"))
            throw new ArgumentException("Unknown history row kind.");
        bool Match(HistoryRow row)
        {
            var msg = row.Message;
            if (query.Kind != null && Kind(msg) != query.Kind) return false;
            var day = DateOnly.FromDateTime(msg.CreatedAt.UtcDateTime);
            if (day < from || day > to) return false;
            var source = msg.Text + " " + string.Join(' ', msg.ToolCalls?.Select(c => c.Arguments) ?? []);
            return groups.Length == 0 || groups.Any(terms => terms.All(t => source.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }

        int hits = 0;
        foreach (var chat in Scope(query))
        {
            token.ThrowIfCancellationRequested();
            var rows = store.Rows(chat.Id);
            int i = rows.Count;
            bool skip = chat.Id == current.Id;
            while (i > 0)
            {
                token.ThrowIfCancellationRequested();
                int upper = i;
                while (i > 0 && rows[--i].Message.Role != Role.User) { }
                if (skip) { skip = false; continue; }
                var turn = rows.Skip(i).Take(upper - i).Where(r => !r.Message.IsPartial &&
                    r.Message.ToolName is not ("recall_history" or "recall_history_python") &&
                    r.Message.ToolCalls?.Any(c => c.Name is "recall_history" or "recall_history_python") != true).ToArray();
                var matched = turn.Where(Match).Select(row => row.Seq).ToArray();
                if (matched.Length == 0) continue;
                result.AppendLine($"[turn seq {turn[0].Seq}-{turn[^1].Seq} · matched {string.Join(", ", matched)}]");
                foreach (var row in turn) WriteRow(result, chat, row);
                if (++hits >= query.K) return;
            }
        }
    }

    private static string Kind(ChatMessage message) => message.Role switch
    {
        Role.Tool => "tool_result", Role.Assistant => "model_turn", _ => "context_msg"
    };

    private static void WriteRow(StringBuilder output, ChatSpec chat, HistoryRow row)
    {
        var msg = row.Message;
        output.AppendLine($"[seq {row.Seq} · {msg.CreatedAt:O} · agent_id={chat.AgentId} session_id={chat.SessionId} · {msg.Role}]");
        if (msg.ToolCallId != null) output.AppendLine($"{msg.ToolName} tool_call_id={msg.ToolCallId}");
        output.AppendLine(msg.Text);
        foreach (var call in msg.ToolCalls ?? []) output.AppendLine($"{call.Name} tool_call_id={call.Id} {call.Arguments}");
        foreach (var image in msg.Attachments ?? []) output.AppendLine($"[attachment {image.Name} {image.MediaType}]");
    }

    private RecallPage Page(string data, RecallQuery query, Attachment[]? media)
    {
        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
        var request = Hash(current.Id + JsonSerializer.Serialize(query with { Cursor = null }));
        var snapshot = Hash(data);
        var offset = 0;
        if (query.Cursor != null)
        {
            string[] parts = query.Cursor.Split('.');
            if (parts.Length != 3 || parts[0] != request ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
                offset <= 0 || offset >= data.Length || char.IsLowSurrogate(data[offset]))
                throw new ArgumentException("Invalid cursor. Reuse the original request parameters.");
            if (parts[1] != snapshot)
            {
                _requested.TryRemove(JsonSerializer.Serialize(query with { Cursor = null }), out _);
                throw new InvalidDataException("History changed. Restart the query without a cursor.");
            }
        }
        var count = TextBounds.Utf8Prefix(data.AsSpan(offset), options.RecallPageBytes - 120);
        var end = offset + count;
        var next = end < data.Length ? $"{request}.{snapshot}.{end}" : null;
        return new(data.Substring(offset, count), next, media);
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d(?:T\d\d:\d\d(?::\d\d(?:\.\d{1,7})?)?(?:Z|[+-]\d\d:\d\d)?)?\z")]
    private static partial Regex IsoDate();

    private static DateOnly ParseDate(string? value)
    {
        if (value == null || !IsoDate().IsMatch(value) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
            throw new ArgumentException("Use an ISO date or timestamp.");
        return DateOnly.FromDateTime(stamp.DateTime);
    }
}
