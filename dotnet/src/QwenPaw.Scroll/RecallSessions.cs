using System.Diagnostics;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed partial class RecallHistory
{
    private sealed record SessionSpan(ChatSpec Chat, long Count, long First, long Last, DateTimeOffset Latest);

    private static void CheckListing(Stopwatch timer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (timer.Elapsed > TimeSpan.FromSeconds(8))
            throw new InvalidDataException("History lookup timed out. Narrow the agent, session or sequence range.");
    }

    private IEnumerable<SessionSpan> SessionSpans(RecallQuery query, bool includeCurrentTurn, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        foreach (var (chat, cutoff) in RetainedScope(query))
        {
            CheckListing(timer, token);
            bool skip = chat.Id == current.Id && !includeCurrentTurn;
            long count = 0, first = 0, last = 0;
            var latest = DateTimeOffset.MinValue;
            foreach (var point in store.Timeline(chat.Id))
            {
                CheckListing(timer, token);
                if (point.IsPartial) continue;
                if (skip)
                {
                    if (point.IsRequest) skip = false;
                    continue;
                }
                if (point.CreatedAt < cutoff) continue;
                first = point.Seq;
                if (count++ == 0) last = first;
                if (point.CreatedAt > latest) latest = point.CreatedAt;
            }
            if (count > 0 || cutoff == DateTimeOffset.MinValue)
                yield return new(chat, count, first, last, count > 0 ? latest : chat.CreatedAt);
        }
    }

    private void WriteSessions(RecallQuery query, RecallRenderer result, bool display, bool includeCurrentTurn,
        CancellationToken token)
    {
        foreach (var span in SessionSpans(query, includeCurrentTurn, token).Take(query.K))
        {
            var chat = span.Chat;
            var range = span.Count == 0 ? "" : display ? $" · #{span.First}–{span.Last}" :
                $" first_seq={span.First} last_seq={span.Last}";
            result.AppendLine(display
                ? $"{chat.Name} · {span.Latest.LocalDateTime:g}{range}\n{chat.AgentId} · {chat.SessionId}"
                : $"{span.Latest:O} agent_id={chat.AgentId} session_id={chat.SessionId} rows={span.Count}{range} {chat.Name}");
        }
    }

    private void WriteAgents(RecallQuery query, RecallRenderer result, bool display, bool includeCurrentTurn,
        CancellationToken token)
    {
        var counts = new Dictionary<string, (int Sessions, long Rows, DateTimeOffset Last)>(StringComparer.Ordinal);
        foreach (var span in SessionSpans(query, includeCurrentTurn, token))
        {
            if (span.Count == 0) continue;
            var agent = span.Chat.AgentId;
            var prior = counts.GetValueOrDefault(agent);
            counts[agent] = (prior.Sessions + 1, prior.Rows + span.Count, prior.Last > span.Latest ? prior.Last : span.Latest);
        }
        foreach (var (agent, info) in counts.OrderByDescending(c => c.Value.Last)
            .ThenBy(c => c.Key, StringComparer.Ordinal).Take(query.K))
            result.AppendLine(display
                ? $"{agent} · {info.Sessions} {(info.Sessions == 1 ? "session" : "sessions")} · " +
                    $"{info.Rows} {(info.Rows == 1 ? "row" : "rows")} · {info.Last.LocalDateTime:g}"
                : $"agent_id={agent} sessions={info.Sessions} rows={info.Rows} last_at={info.Last:O}");
    }

    private void WriteSession(RecallQuery query, RecallRenderer result, bool display, bool includeCurrentTurn,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(query.SessionId)) throw new ArgumentException("Supply session_id.");
        if (query.Lo <= 0 || query.Hi <= 0 || query.Lo > query.Hi)
            throw new ArgumentException("Supply positive seq bounds in ascending order.");
        var timer = Stopwatch.StartNew();
        // One session ID may occur in multiple agents. Merge their cursors without materializing the conversations.
        var readers = new List<IEnumerator<HistoryRow>>();
        var queue = new PriorityQueue<(ChatSpec Chat, IEnumerator<HistoryRow> Rows), long>();
        try
        {
            foreach (var (chat, cutoff) in RetainedScope(query))
            {
                CheckListing(timer, token);
                if (readers.Count >= 32)
                    throw new ArgumentException("More than 32 sessions have this ID. Specify agent_id.");
                var rows = Rows(chat, cutoff).GetEnumerator();
                readers.Add(rows);
                if (rows.MoveNext()) queue.Enqueue((chat, rows), rows.Current.Seq);
            }
            while (queue.TryDequeue(out var next, out var seq))
            {
                CheckListing(timer, token);
                if (result.Length >= 16 * 1024 * 1024)
                {
                    result.AppendLine($"Partial session. Continue with lo={seq} and no cursor.");
                    break;
                }
                WriteRow(result, next.Chat, next.Rows.Current, display);
                if (next.Rows.MoveNext()) queue.Enqueue(next, next.Rows.Current.Seq);
            }
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
        }

        IEnumerable<HistoryRow> Rows(ChatSpec chat, DateTimeOffset cutoff)
        {
            long lo = query.Lo ?? 1, hi = query.Hi ?? long.MaxValue;
            if (chat.Id == current.Id && !includeCurrentTurn)
            {
                // Appending recall tool calls and results must not invalidate a page of past conversation.
                long active = 0;
                foreach (var point in store.Timeline(chat.Id))
                {
                    CheckListing(timer, token);
                    if (point.IsPartial || !point.IsRequest) continue;
                    active = point.Seq;
                    break;
                }
                hi = Math.Min(hi, active - 1);
            }
            if (hi < lo) yield break;
            foreach (var row in store.Scan(chat.Id, lo, hi))
            {
                CheckListing(timer, token);
                if (!row.Message.IsPartial && row.Message.CreatedAt >= cutoff) yield return row;
            }
        }
    }
}
