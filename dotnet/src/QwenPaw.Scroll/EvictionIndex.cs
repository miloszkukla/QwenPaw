using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public sealed record IndexLine(long Lo, long Hi, string First, string Last);
public sealed record IndexBlock(long Lo, long Hi, List<IndexLine> Lines);

/// <summary>Tier zero holds new evictions. At ten blocks, carry the oldest nine
/// into a single block of endpoint spans and keep the newest one.</summary>
public sealed partial class EvictionIndex
{
    public List<List<IndexBlock>> Tiers { get; init; } = [];

    public static string? Headline(string text) => ScrollHeadlines.Split(text).Headline;

    public static string VisibleText(ChatMessage message) => message.Role == Role.Assistant
        ? ScrollHeadlines.Split(message.Text, message.IsPartial).Text : message.Text;

    public void Add(IReadOnlyList<HistoryRow> rows)
    {
        if (rows.Count == 0) return;
        var lo = rows[0].Seq;
        var hi = rows[^1].Seq;
        var lines = new List<IndexLine>();
        foreach (var row in rows)
            if (row.Message.Role == Role.Assistant && Headline(row.Message.Text) is { Length: > 0 } label)
            {
                label = ContinuationSummary.Redact(label);
                lines.Add(new(row.Seq, row.Seq, label, label));
            }
        if (lines.Count == 0) lines.Add(new(lo, hi, "(no milestone)", "(no milestone)"));
        var block = new IndexBlock(lo, hi, lines);
        for (int tier = 0; ; tier++)
        {
            if (tier == Tiers.Count) Tiers.Add([]);
            var bucket = Tiers[tier];
            bucket.Add(block);
            if (bucket.Count < 10) break;
            var older = bucket.Take(9).ToArray();
            block = new(older[0].Lo, older[^1].Hi, older.Select(b =>
                new IndexLine(b.Lo, b.Hi, b.Lines[0].First, b.Lines[^1].Last)).ToList());
            bucket.RemoveRange(0, 9);
        }
    }

    public string Describe(int detailBudget = 12_000)
    {
        if (Tiers.Count == 0) return "";
        var text = new StringBuilder("[context compressed] Archived evidence. Expand a sequence range with ")
            .AppendLine("recall_history(op=\"expand\", lo, hi), or use op=\"search\" with keywords.");
        var remaining = detailBudget;
        for (int tier = Tiers.Count - 1; tier >= 0; tier--)
        {
            text.AppendLine($"===== Tier {tier} =====");
            foreach (var block in Tiers[tier])
            {
                text.AppendLine($"  [seq {block.Lo}-{block.Hi}]");
                foreach (var line in block.Lines)
                {
                    if (remaining <= 0) break;
                    string label = line.First == line.Last ? line.First : $"{line.First} – {line.Last}";
                    label = TextBounds.Clip(label, Math.Min(400, remaining)).Replace("<", "‹").Replace(">", "›");
                    string span = line.Lo == line.Hi ? $"{line.Lo}" : $"{line.Lo}-{line.Hi}";
                    text.AppendLine($"    · seq {span}  ⟦ {label} ⟧");
                    remaining -= label.Length + span.Length + 16;
                }
            }
        }
        return text.ToString().TrimEnd();
    }
}

public static class TextBounds
{
    public static string Clip(string value, int characters)
    {
        if (characters >= value.Length) return value;
        if (characters <= 0) return "";
        return value[..(char.IsHighSurrogate(value[characters - 1]) ? characters - 1 : characters)];
    }

    public static int Utf8Prefix(ReadOnlySpan<char> text, int bytes)
    {
        int length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes -= rune.Utf8SequenceLength;
            if (bytes < 0) break;
            length += rune.Utf16SequenceLength;
        }
        return length;
    }
}
