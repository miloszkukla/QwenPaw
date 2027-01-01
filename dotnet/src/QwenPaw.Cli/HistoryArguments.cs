using System.Globalization;
using QwenPaw.Scroll;

namespace QwenPaw.Cli;

internal static class HistoryArguments
{
    internal static (RecallQuery Query, bool Json) Parse(string[] args)
    {
        if (args.Length == 0) throw Usage();
        string op = args[0];
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> words = [];
        for (int i = 1; i < args.Length; i++)
        {
            string item = args[i];
            if (item == "--")
            {
                words.AddRange(args[(i + 1)..]);
                break;
            }
            if (!item.StartsWith("--", StringComparison.Ordinal))
            {
                words.Add(item);
                continue;
            }
            if (options.ContainsKey(item)) throw new ArgumentException($"Specify {item} only once.");
            if (item is "--json" or "--all-agents" or "--inclusive") options.Add(item, "true");
            else
            {
                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Supply a value for {item}.");
                options.Add(item, args[i]);
            }
        }

        string? Value(string id) => options.Remove(id, out var value) ? value : null;
        static long Sequence(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
            out var seq) && seq > 0 ? seq : throw new ArgumentException("Use a positive sequence number.");
        int Limit() => Value("--limit") is not { } raw ? 10 :
            int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) && limit is >= 1 and <= 100
                ? limit : throw new ArgumentException("Choose a limit from 1 to 100.");

        bool json = options.Remove("--json");
        RecallQuery query = op switch
        {
            "search" => new("search", Query: words.Count == 0 ? null : string.Join(" ", words), K: Limit(),
                Kind: Value("--kind"), CreatedOn: Value("--on"), CreatedFrom: Value("--from"), CreatedTo: Value("--to")),
            "expand" when words.Count is 1 or 2 => new("expand", Sequence(words[0]), Sequence(words[^1])),
            "tool" when words.Count == 1 => new("recall_tool", ToolCallId: words[0],
                Seq: Value("--seq") is { } sequence ? Sequence(sequence) : null),
            "sessions" when words.Count == 0 => new("sessions", K: Limit()),
            "session" when words.Count == 1 && !string.IsNullOrWhiteSpace(words[0]) =>
                new("session", SessionId: words[0], Lo: Value("--lo") is { } lo ? Sequence(lo) : null,
                    Hi: Value("--hi") is { } hi ? Sequence(hi) : null),
            "agents" when words.Count == 0 => new("agents", K: Limit()),
            "days" when words.Count == 2 => new("days_between", Start: words[0], End: words[1],
                Inclusive: options.Remove("--inclusive")),
            _ => throw Usage()
        };
        if (op != "days")
            query = query with { SessionId = query.SessionId ?? Value("--session"), AgentId = Value("--source-agent"),
                AllAgents = options.Remove("--all-agents"), Cursor = Value("--cursor") };
        if (options.Count != 0) throw new ArgumentException($"Unsupported option for {op}. See qwenpaw help.");
        if (query.AgentId != null && query.AllAgents) throw new ArgumentException("Choose one source agent or all agents.");
        if (op == "search" && string.IsNullOrWhiteSpace(query.Query) && query.CreatedOn == null &&
            query.CreatedFrom == null && query.CreatedTo == null)
            throw new ArgumentException("Supply search terms or a date filter.");
        if (query.CreatedOn != null && (query.CreatedFrom != null || query.CreatedTo != null))
            throw new ArgumentException("Choose a single day or a range.");
        if (query.Lo > query.Hi) throw new ArgumentException("Use ascending sequence numbers.");
        return (query, json);

        static ArgumentException Usage() => new("Use search, expand, tool, sessions, session, agents or days. See qwenpaw help.");
    }
}
