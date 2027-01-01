using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed partial class RecallHistory
{
    // One UTC instant per read, even across many sessions and agents. Only the recall projection
    // is filtered. The active context and the owner's stored messages keep their original rows.
    private IEnumerable<(ChatSpec Chat, DateTimeOffset Cutoff)> RetainedScope(RecallQuery query, bool onlyCurrent = false)
    {
        var latest = ScrollOptions.Saved(store, current.AgentId);
        var authorized = Scope(query, latest, onlyCurrent);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        DateTimeOffset Cutoff(ScrollOptions settings)
        {
            settings.Validate();
            if (settings.HistoryRetentionDays == 0) return DateTimeOffset.MinValue;
            long ticks = now.UtcTicks - settings.HistoryRetentionDays * TimeSpan.TicksPerDay;
            return new(Math.Max(0, ticks), TimeSpan.Zero);
        }

        // A running turn may have captured its options before a stricter policy was saved.
        var limit = Cutoff(options);
        var saved = Cutoff(latest ?? new());
        if (saved > limit) limit = saved;
        var cutoffs = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        {
            [current.AgentId] = limit
        };
        foreach (var chat in authorized)
        {
            if (!cutoffs.TryGetValue(chat.AgentId, out var cutoff))
            {
                cutoff = Cutoff(ScrollOptions.Load(store, chat.AgentId));
                if (cutoff < limit) cutoff = limit;
                cutoffs.Add(chat.AgentId, cutoff);
            }
            yield return (chat, cutoff);
        }
    }
}
