using System.Collections.Concurrent;
using System.Globalization;
using System.Diagnostics;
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
public sealed partial class RecallHistory(IPawStore store, ChatSpec current, ScrollOptions options, TimeProvider? clock = null)
{
    private static readonly JsonSerializerOptions Wire = new()
    {
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly ConcurrentDictionary<string, byte> _requested = new();
    private readonly bool _storedWideGrant = options.AllowCrossAgentRecall &&
        ScrollOptions.Saved(store, current.AgentId)?.AllowCrossAgentRecall == true;

    public static ToolDefinition Definition { get; } = new("recall_history",
        "Read verbatim history. expand: lo..hi in this chat. search: words (uppercase AND, OR, NOT), optional dates, k matches with complete user turns. " +
        "recall_tool: exact tool_call_id and optional result seq for repeated IDs. days_between: ISO dates. Continue using the same parameters and returned cursor. " +
        "Do not repeat a page. Use sessions for conversation ranges, session with session_id for past rows oldest first, " +
        "or agents for counts in the permitted scope. Search and session omit the active turn.",
        """
        {"type":"object","properties":{
          "op":{"type":"string","enum":["expand","search","recall_tool","days_between","sessions","session","agents"]},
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
            token.ThrowIfCancellationRequested();
            var query = JsonSerializer.Deserialize<RecallQuery>(call.Arguments, Wire)
                ?? throw new ArgumentException("Provide recall arguments.");
            claim = JsonSerializer.Serialize(query);
            if (!_requested.TryAdd(claim, 0))
                return Task.FromResult(Reply("This recall page was already requested. Use next_cursor or refine the query.", true));
            var page = Read(query, token);
            return Task.FromResult(Reply(page.ToString(), media: page.Attachments));
        }
        catch (OperationCanceledException)
        {
            if (claim != null) _requested.TryRemove(claim, out _);
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or InvalidDataException
            or UnauthorizedAccessException or KeyNotFoundException)
        {
            if (claim != null) _requested.TryRemove(claim, out _);
            return Task.FromResult(Reply("RECALL FAILED — " + ex.Message, true));
        }
    }

    private bool LocalOwner => current is { UserId: "local", Channel: "console", Source: "chat" };

    private ChatSpec SavedChat()
    {
        var saved = store.GetChat(current.Id);
        if (saved == null || saved.AgentId != current.AgentId || saved.UserId != current.UserId ||
            saved.Channel != current.Channel || saved.Source != current.Source ||
            saved.StorageId != current.StorageId || saved.SessionId != current.SessionId)
            throw new UnauthorizedAccessException("The selected conversation is unavailable.");
        return saved;
    }

    private IEnumerable<ChatSpec> Scope(RecallQuery query, ScrollOptions? latest, bool onlyCurrent = false)
    {
        // A remote participant can never search another participant's chat. A local
        // operator must explicitly enable wider agent access before requesting it.
        var saved = SavedChat();
        bool local = LocalOwner;
        bool wider = query.AllAgents || query.AgentId != null && query.AgentId != current.AgentId;
        if (wider && (!local || !options.AllowCrossAgentRecall || !(latest?.AllowCrossAgentRecall ?? !_storedWideGrant)))
            throw new UnauthorizedAccessException("Cross-agent recall is disabled.");
        if (query.AllAgents && query.AgentId != null)
            throw new ArgumentException("Choose one agent or all agents.");
        IEnumerable<ChatSpec> chats;
        if (!local || onlyCurrent) chats = [saved];
        else
        {
            IEnumerable<string> ids = query.AgentId != null ? [query.AgentId]
                : query.AllAgents ? store.Agents().Select(a => a.Id) : [current.AgentId];
            chats = ids.SelectMany(id => store.Chats(id, includeArchived: true))
                .Where(c => c.UserId == current.UserId && c.Channel == current.Channel && c.Source == "chat");
        }
        if (query.SessionId != null) chats = chats.Where(c => c.SessionId == query.SessionId);
        return chats.OrderByDescending(c => c.Id == current.Id).ThenByDescending(c => c.UpdatedAt);
    }

    public RecallPage Read(RecallQuery query, CancellationToken token = default) =>
        ReadCore(query, false, false, token);

    /// <summary>Owner inspection retains sequence and session metadata, including the last completed turn.</summary>
    public RecallPage ReadForInspection(RecallQuery query, bool active, CancellationToken token = default) =>
        ReadCore(query, false, !active && query.Op is "search" or "session" or "sessions" or "agents", token);

    private static bool Excluded(ChatMessage message)
    {
        static bool Recall(string? name) => name is "recall_history" or "recall_history_sql" or "recall_history_python" or "recall_context";
        return message.IsPartial || message.ContextTag == "batch_recall" || Recall(message.ToolName) ||
            message.ToolCalls?.Any(c => Recall(c.Name)) == true;
    }

    /// <summary>Check access to turn-local analysis data without scanning history.</summary>
    public void RequireAnalysisAccess()
    {
        if (!LocalOwner) throw new UnauthorizedAccessException("History analysis requires a local chat.");
        _ = SavedChat();
    }

    /// <summary>Scoped rows for a private, read-only analysis snapshot. Never expose a database handle.</summary>
    public IEnumerable<(ChatSpec Chat, HistoryRow Row, string Kind)> AnalysisRows(string? sessionId = null,
        long? lo = null, long? hi = null, bool includeCurrentTurn = false, CancellationToken token = default)
    {
        if (lo <= 0 || hi <= 0 || lo > hi) throw new ArgumentException("Supply positive seq bounds in ascending order.");
        if (!LocalOwner)
            throw new UnauthorizedAccessException("History analysis requires a local chat.");
        var timer = Stopwatch.StartNew();
        foreach (var (chat, cutoff) in RetainedScope(new("sessions", SessionId: sessionId)))
        {
            token.ThrowIfCancellationRequested();
            bool skip = chat.Id == current.Id && !includeCurrentTurn;
            // Locate the active request before applying hi, even when the range ends inside this turn.
            foreach (var row in store.Scan(chat.Id, lo ?? 1, skip ? long.MaxValue : hi ?? long.MaxValue, newestFirst: true))
            {
                token.ThrowIfCancellationRequested();
                if (timer.Elapsed > TimeSpan.FromSeconds(8))
                    throw new InvalidDataException("History projection timed out. Narrow the session or sequence range.");
                if (row.Message.IsPartial) continue;
                if (skip)
                {
                    if (row.Message.IsRequest) skip = false;
                    continue;
                }
                if (row.Seq > hi || row.Message.CreatedAt < cutoff || Excluded(row.Message)) continue;
                yield return (chat, row, Kind(row.Message));
            }
        }
    }

    /// <summary>A local reader sees chat names and message text. Keep the model wire format separate.</summary>
    public RecallPage ReadForDisplay(RecallQuery query, bool includeCurrentTurn, CancellationToken token = default) =>
        ReadCore(query, true, includeCurrentTurn, token);

    private RecallPage ReadCore(RecallQuery query, bool display, bool includeCurrentTurn, CancellationToken token)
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
        options.Validate();
        using var result = new RecallRenderer(current.Id, query, options.RecallPageBytes, display, includeCurrentTurn);
        Attachment[]? media = null;
        switch (query.Op)
        {
            case "sessions":
                WriteSessions(query, result, display, includeCurrentTurn, token);
                break;
            case "agents":
                WriteAgents(query, result, display, includeCurrentTurn, token);
                break;
            case "session":
                WriteSession(query, result, display, includeCurrentTurn, token);
                break;
            case "expand":
                var lo = query.Lo ?? query.Seq;
                var hi = query.Hi ?? query.Seq ?? lo;
                if (lo is null or <= 0 || hi is null || hi < lo)
                    throw new ArgumentException("Supply positive lo and hi in ascending order.");
                var targets = RetainedScope(query, onlyCurrent: query.SessionId == null && !query.AllAgents && query.AgentId == null);
                foreach (var (chat, cutoff) in targets)
                    foreach (var row in store.Scan(chat.Id, lo.Value, hi.Value))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!row.Message.IsPartial && row.Message.CreatedAt >= cutoff) WriteRow(result, chat, row, display);
                    }
                break;
            case "recall_tool":
                if (string.IsNullOrWhiteSpace(query.ToolCallId))
                    throw new ArgumentException("Supply tool_call_id.");
                if (query.Seq <= 0) throw new ArgumentException("Supply a positive result sequence.");
                foreach (var (chat, cutoff) in RetainedScope(query))
                {
                    token.ThrowIfCancellationRequested();
                    HistoryRow? output = null, input = null;
                    foreach (var row in store.Scan(chat.Id, toSeq: query.Seq ?? long.MaxValue, newestFirst: true))
                    {
                        token.ThrowIfCancellationRequested();
                        if (row.Message.IsPartial) continue;
                        if (output == null)
                        {
                            if (query.Seq != null && row.Seq < query.Seq) break;
                            if (row.Message.CreatedAt >= cutoff && row.Message.Role == Role.Tool && row.Message.ToolCallId == query.ToolCallId)
                                output = row;
                        }
                        else if (row.Message.IsRequest) break;
                        else if (row.Message.ToolCalls?.Any(c => c.Id == query.ToolCallId) == true)
                        {
                            // An expired request still ends the group. Never pair a recent result
                            // with an earlier invocation that reused the same provider ID.
                            if (row.Message.CreatedAt >= cutoff && row.Message.Role == Role.Assistant && row.Message.ToolCalls.Any(c =>
                                c.Id == query.ToolCallId && (string.IsNullOrEmpty(output.Message.ToolName) ||
                                    c.Name == output.Message.ToolName))) input = row;
                            break;
                        }
                    }
                    if (output == null) continue;
                    if (input != null) WriteRow(result, chat, input, display);
                    WriteRow(result, chat, output, display);
                    if (query.Cursor == null) media = output.Message.Attachments;
                    break;
                }
                break;
            case "search":
                Search(query, result, display, includeCurrentTurn, token);
                break;
            default:
                throw new ArgumentException("Expected expand, search, recall_tool, days_between, sessions, session or agents.");
        }
        try { return result.Finish(media); }
        catch (InvalidDataException) when (query.Cursor != null)
        {
            _requested.TryRemove(JsonSerializer.Serialize(query with { Cursor = null }), out _);
            throw;
        }
    }

    private void Search(RecallQuery query, RecallRenderer result, bool display, bool includeCurrentTurn, CancellationToken token)
    {
        if (query.CreatedOn != null && (query.CreatedFrom != null || query.CreatedTo != null))
            throw new ArgumentException("Use created_on or a range.");
        var from = (query.CreatedOn ?? query.CreatedFrom) is { } start ? ParseDate(start) : DateOnly.MinValue;
        var to = (query.CreatedOn ?? query.CreatedTo) is { } end ? ParseDate(end) : DateOnly.MaxValue;
        if (from > to) throw new ArgumentException("Date range is reversed.");
        if (query.Query?.Length > 2000) throw new ArgumentException("Search query is too long.");
        var groups = SearchTerms(query.Query);
        if (groups.Count == 0 && from == DateOnly.MinValue && to == DateOnly.MaxValue)
            throw new ArgumentException("Provide keywords or a date filter.");
        if (query.Kind is not (null or "model_turn" or "context_msg" or "tool_result"))
            throw new ArgumentException("Unknown history row kind.");
        bool Match(HistoryRow row)
        {
            var msg = row.Message;
            if (query.Kind != null && Kind(msg) != query.Kind) return false;
            var day = DateOnly.FromDateTime(msg.CreatedAt.UtcDateTime);
            if (day < from || day > to) return false;
            if (groups.Count == 0) return true;
            bool Contains(string term) => msg.Text.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                msg.ToolName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                msg.Attachments?.Any(a => a.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    a.MediaType.Contains(term, StringComparison.OrdinalIgnoreCase)) == true ||
                msg.ToolCalls?.Any(c => c.Arguments.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    c.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) == true;
            return groups.Any(terms => terms.All(t => Contains(t.Term) != t.Negative));
        }

        int hits = 0, remainingRows = 1000;
        long remainingBytes = 4 * 1024 * 1024;
        var elapsed = Stopwatch.StartNew();
        foreach (var (chat, cutoff) in RetainedScope(query))
        {
            token.ThrowIfCancellationRequested();
            bool skip = chat.Id == current.Id && !includeCurrentTurn;
            Queue<(HistoryRow Row, long Size)> turn = [];
            List<long> matched = [];
            long bytes = 0, startSeq = 0, endSeq = 0;
            string? truncated = null;
            bool CommitTurn()
            {
                if (matched.Count > 0)
                {
                    matched.Reverse();
                    result.AppendLine(display ? $"{chat.Name} · matched {string.Join(", ", matched)}\n{chat.AgentId} · {chat.SessionId}" :
                        $"[turn seq {startSeq}-{endSeq} · matched {string.Join(", ", matched)}]");
                    if (truncated != null)
                        result.AppendLine($"Results are partial. Reached the total turn {truncated} budget. " +
                            $"Use expand on a smaller range within seq {startSeq}-{endSeq}.");
                    foreach (var (row, _) in turn.Reverse())
                    {
                        token.ThrowIfCancellationRequested();
                        WriteRow(result, chat, row, display);
                    }
                    if (truncated != null || ++hits >= query.K) return true;
                    remainingBytes -= bytes;
                    remainingRows -= turn.Count;
                }
                turn.Clear();
                matched.Clear();
                truncated = null;
                endSeq = bytes = 0;
                return false;
            }

            foreach (var row in store.Scan(chat.Id, newestFirst: true))
            {
                token.ThrowIfCancellationRequested();
                if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
                    throw new InvalidDataException("History search timed out. Narrow the session or date range.");
                var msg = row.Message;
                if (msg.IsPartial) continue;
                if (skip)
                {
                    if (msg.IsRequest) skip = false;
                    continue;
                }
                if (msg.CreatedAt < cutoff)
                {
                    // Filter before matching and rendering, but preserve turn boundaries even
                    // for imported histories whose timestamps do not follow sequence order.
                    if (msg.IsRequest && CommitTurn()) return;
                    continue;
                }
                if (Excluded(msg)) continue;
                startSeq = row.Seq;
                if (endSeq == 0) endSeq = row.Seq;
                if (matched.Count < 1000 && Match(row)) matched.Add(row.Seq);

                // Scanning backwards, discard the newest rows first to retain the user
                // request. Only matching turns consume the shared expansion budget.
                long size = Encoding.UTF8.GetByteCount(msg.Text) +
                    (msg.ToolCalls?.Sum(c => (long)Encoding.UTF8.GetByteCount(c.Arguments)) ?? 0);
                var projected = msg with
                {
                    Reasoning = null,
                    Attachments = msg.Attachments?.Select(a => a with { DataBase64 = "" }).ToArray(),
                    ToolCalls = msg.ToolCalls?.Select(c => c with { ThoughtSignature = null }).ToArray()
                };
                turn.Enqueue((row with { Message = projected }, size));
                bytes += size;
                while (bytes > remainingBytes || turn.Count > remainingRows)
                {
                    truncated ??= bytes > remainingBytes ? "byte" : "row";
                    bytes -= turn.Dequeue().Size;
                }
                if (msg.IsRequest && CommitTurn()) return;
            }
            if (CommitTurn()) return;
        }
    }

    private static string Kind(ChatMessage message) => message.Role switch
    {
        Role.Tool => "tool_result", Role.Assistant => "model_turn", _ => "context_msg"
    };

    private static void WriteRow(RecallRenderer output, ChatSpec chat, HistoryRow row, bool display)
    {
        var msg = row.Message;
        if (display && output.Length > 0) output.AppendLine();
        output.AppendLine(display ? $"#{row.Seq} · {msg.Role} · {msg.CreatedAt.LocalDateTime:g}" :
            $"[seq {row.Seq} · {msg.CreatedAt:O} · agent_id={chat.AgentId} session_id={chat.SessionId} · {msg.Role}]");
        if (msg.ToolCallId != null) output.AppendLine($"{msg.ToolName} tool_call_id={msg.ToolCallId}");
        output.AppendLine(display ? EvictionIndex.VisibleText(msg) : msg.Text);
        foreach (var call in msg.ToolCalls ?? []) output.AppendLine($"{call.Name} tool_call_id={call.Id} {call.Arguments}");
        foreach (var image in msg.Attachments ?? []) output.AppendLine($"[attachment {image.Name} {image.MediaType}]");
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
