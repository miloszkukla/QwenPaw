using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

internal sealed partial class LegacyScrollCheckpoints
{
    private EvictionIndex RebuildIndex(JsonElement tiers, IReadOnlyList<LegacyScrollRow> rows, HistoryRow[] native,
        out int live)
    {
        Require(tiers.GetArrayLength() is > 0 and <= 8);
        var position = new Dictionary<long, int>(rows.Count);
        for (int i = 0; i < rows.Count; i++) position.Add(rows[i].Source, i);
        var result = new EvictionIndex();
        for (int i = 0; i < tiers.GetArrayLength(); i++) result.Tiers.Add([]);

        // Python numbers history globally. Its older tiers precede the recent
        // ones. Walk the imported chat in order, accounting for every row once.
        int next = 0;
        for (int tier = tiers.GetArrayLength() - 1; tier >= 0; tier--)
        {
            Require(tiers[tier].GetArrayLength() is > 0 and < 10);
            foreach (var block in tiers[tier].EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                int start = position[block.GetProperty("seq_lo").GetInt64()];
                int end = position[block.GetProperty("seq_hi").GetInt64()];
                Require(start == next && start <= end && end + 1 < rows.Count &&
                    native[start].Message.IsRequest && native[end + 1].Message.IsRequest);
                var lines = block.GetProperty("lines");
                if (tier == 0)
                {
                    var rebuilt = FromRows(native, start, end);
                    Require(lines.GetArrayLength() == rebuilt.Lines.Count);
                    var addresses = new Dictionary<long, long>();
                    for (int i = start; i <= end; i++) addresses.Add(native[i].Seq, rows[i].Source);
                    for (int i = 0; i < rebuilt.Lines.Count; i++)
                    {
                        var line = rebuilt.Lines[i];
                        CheckLine(lines[i], addresses[line.Lo], addresses[line.Hi]);
                    }
                    result.Tiers[tier].Add(rebuilt);
                }
                else
                {
                    // A rolled-up block represents exactly nine earlier blocks.
                    // Keep the ranges but derive both labels from native messages.
                    Require(lines.GetArrayLength() == 9);
                    var spans = new List<IndexLine>(9);
                    int cursor = start;
                    foreach (var line in lines.EnumerateArray())
                    {
                        Require(line.GetArrayLength() == 4);
                        int last = position[line[1].GetInt64()];
                        Require(cursor <= last && last <= end && native[cursor].Message.IsRequest);
                        CheckLine(line, rows[cursor].Source, rows[last].Source);
                        var child = FromRows(native, cursor, last);
                        spans.Add(new(child.Lo, child.Hi, child.Lines[0].First, child.Lines[^1].Last));
                        cursor = last + 1;
                    }
                    Require(cursor == end + 1);
                    result.Tiers[tier].Add(new(native[start].Seq, native[end].Seq, spans));
                }
                next = end + 1;
            }
        }
        live = next;
        Require(live > 0 && live < native.Length && result.Covers(native[live - 1].Seq));
        return result;
    }

    private static void CheckLine(JsonElement line, long lo, long hi)
    {
        Require(line.GetArrayLength() == 4 && line[0].GetInt64() == lo && line[1].GetInt64() == hi &&
            line[2].ValueKind == JsonValueKind.String && line[3].ValueKind == JsonValueKind.String);
    }

    private static IndexBlock FromRows(HistoryRow[] native, int start, int end)
    {
        var index = new EvictionIndex();
        index.Add(new ArraySegment<HistoryRow>(native, start, end - start + 1));
        var block = index.Tiers[0][0];
        foreach (var line in block.Lines)
            Require(!line.First.Contains("system-info", StringComparison.OrdinalIgnoreCase) && !line.First.Any(char.IsControl));
        return block;
    }
}
