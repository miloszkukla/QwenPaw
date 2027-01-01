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

    public bool Covers(long through)
    {
        if (Tiers == null || through < 0 || through == long.MaxValue) return false;
        long last = 0;
        for (int tier = Tiers.Count - 1; tier >= 0; tier--)
        {
            if (Tiers[tier] is not { Count: > 0 and < 10 } blocks) return false;
            foreach (var block in blocks)
            {
                if (block?.Lines is not { Count: > 0 } || block.Lo <= last || block.Hi < block.Lo || block.Hi > through)
                    return false;
                last = block.Lo - 1;
                foreach (var line in block.Lines)
                {
                    if (line == null || line.Lo <= last || line.Hi < line.Lo || line.Hi > block.Hi ||
                        string.IsNullOrEmpty(line.First) || string.IsNullOrEmpty(line.Last)) return false;
                    last = line.Hi;
                }
                if (tier > 0 && (block.Lines.Count != 9 || block.Lines[0].Lo != block.Lo || last != block.Hi))
                    return false;
                last = block.Hi;
            }
        }
        return last == through;
    }

    private const string Preamble = "[context compressed] Archived evidence. Expand a sequence range with " +
        "recall_history(op=\"expand\", lo, hi), or use op=\"search\" with keywords.";

    // Directory pressure changes the model view only. Keep both endpoints of a carried
    // span visible, then reduce whole blocks, then retain one exact global pointer.
    public string Describe(int detailBudget = 12_000) => Describe(detailBudget, chinese: false);

    internal string Describe(int detailBudget, bool chinese)
    {
        if (Tiers.Count == 0) return "";
        var directory = Directory(detailBudget, false, chinese) ?? Directory(detailBudget, true, chinese) ?? GlobalSpan(chinese);
        var preamble = chinese
            ? "[context compressed] 归档索引。用 recall_history(op=\"expand\", lo, hi) 查看指定 seq 范围，或用 op=\"search\" 搜索关键词。"
            : Preamble;
        return preamble + "\n" + directory;
    }

    internal string FullDirectory() => Directory(null, false) ?? "";

    internal string GlobalSpan(bool chinese = false)
    {
        var lo = Tiers[^1][0].Lo;
        var hi = Tiers[0][^1].Hi;
        if (chinese) return $"[seq {lo}-{hi}] 明细已折叠。用 recall_history(op=\"expand\", lo={lo}, hi={hi}) 查看原文。";
        return $"[seq {lo}-{hi}] Details folded. Use recall_history(op=\"expand\", lo={lo}, hi={hi})";
    }

    private string? Directory(int? budget, bool endpoints, bool chinese = false)
    {
        var text = new StringBuilder();
        bool Append(long lo, long hi, string first, string last)
        {
            string Label(string value) => (budget == null ? value : TextBounds.Clip(value, first == last ? 400 : 200))
                .Replace("<", "‹").Replace(">", "›");
            string label = first == last ? Label(first) : $"{Label(first)} – {Label(last)}";
            string span = lo == hi ? $"{lo}" : $"{lo}-{hi}";
            text.AppendLine($"    · seq {span}  ⟦ {label} ⟧");
            return text.Length - Environment.NewLine.Length > budget;
        }
        for (int tier = Tiers.Count - 1; tier >= 0; tier--)
        {
            string suffix = endpoints ? (chinese ? " (明细已折叠)" : " (details folded)") : "";
            text.AppendLine($"===== Tier {tier}{suffix} =====");
            foreach (var block in Tiers[tier])
            {
                if (endpoints)
                {
                    if (Append(block.Lo, block.Hi, block.Lines[0].First, block.Lines[^1].Last)) return null;
                    continue;
                }
                text.AppendLine($"  [seq {block.Lo}-{block.Hi}]");
                foreach (var line in block.Lines)
                    if (Append(line.Lo, line.Hi, line.First, line.Last)) return null;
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
