using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

/// <summary>Replay upstream Scroll results without loading Python or a model. See Fixtures/Scroll.</summary>
public sealed class ScrollReferenceTests
{
    private static GZipStream Input(string name)
    {
        var stream = typeof(ScrollReferenceTests).Assembly.GetManifestResourceStream("Scroll." + name + ".gz");
        return new(stream ?? throw new FileNotFoundException(name), CompressionMode.Decompress);
    }

    [Fact]
    public void TokenCountsMatchTheOriginalTokenizer()
    {
        using var input = Input("tokens.json");
        using var data = JsonDocument.Parse(input);
        int count = 0;
        foreach (var sample in data.RootElement.EnumerateObject())
        {
            int expected = sample.Value.GetInt32();
            int actual = QwenTokenCounter.Instance.Count(sample.Name);
            count++;
            if (expected != actual)
                Assert.Fail($"Tokenizer example {count} expected {expected} tokens and received {actual}.");
        }
        Assert.Equal(4746, count);
    }

    [Fact]
    public void SparseSequencesKeepTheirTierRangesAndEndpointLabelsAcrossRestarts()
    {
        var index = new EvictionIndex();
        using var expected = new StreamReader(Input("tiers.jsonl"));
        using var input = new StreamReader(Input("batches.jsonl"));
        int count = 0, checks = 0, rows = 0;
        while (input.ReadLine() is { } sample)
        {
            ++count;
            using var doc = JsonDocument.Parse(sample);
            var batch = doc.RootElement[1].EnumerateArray().Select(e =>
            {
                var label = e[1].GetString();
                return new HistoryRow(e[0].GetInt64(), new ChatMessage(Role.Assistant,
                    label == null ? "Confirmed." : $"Confirmed.\n⟦ {label} ⟧"));
            }).ToArray();
            rows += batch.Length;
            index.Add(batch);
            Assert.True(index.Covers(batch[^1].Seq), $"Missing coverage at eviction {count}.");
            if (!doc.RootElement[0].GetBoolean()) continue;
            ++checks;
            var state = JsonSerializer.SerializeToNode(index.Tiers.Select(t => t.Select(b => new
            {
                seq_lo = b.Lo,
                seq_hi = b.Hi,
                lines = b.Lines.Select(l => new object[] { l.Lo, l.Hi, l.First, l.Last })
            })));
            var source = JsonNode.Parse(expected.ReadLine() ?? throw new EndOfStreamException());
            Assert.True(JsonNode.DeepEquals(source, state), $"Index diverged at eviction {count}.");
            index = JsonSerializer.Deserialize<EvictionIndex>(JsonSerializer.Serialize(index))!;
        }
        Assert.Null(expected.ReadLine());
        Assert.Equal((12001, 460, 47652, 5), (count, checks, rows, index.Tiers.Count));
    }

    [Fact]
    public void MixedScriptMilestonesMatchBothDirectoryViewsAtExactCharacterLimits()
    {
        using var input = new StreamReader(Input("views.jsonl"));
        int total = 0;
        while (input.ReadLine() is { } line)
        {
            ++total;
            var labels = JsonSerializer.Deserialize<string[]>(line)!;
            var index = new EvictionIndex { Tiers = [[new(1, 11, [new(1, 11, labels[0], labels[1])])]] };
            string expanded = $"===== Tier 0 =====\n  [seq 1-11]\n    · seq 1-11  ⟦ {labels[2]} ⟧";
            int budget = expanded.EnumerateRunes().Count();
            bool Expanded(string s) => s.EndsWith("\n" + expanded, StringComparison.Ordinal);
            Assert.True(Expanded(index.Describe()), $"Expanded label differs in case {total}.");
            Assert.True(Expanded(index.Describe(budget)), $"Exact limit differs in case {total}.");
            Assert.False(Expanded(index.Describe(budget - 1)), $"Exceeded limit in case {total}.");

            var block = index.Tiers[0][0];
            block.Lines.Clear();
            for (int i = 1; i <= 11; i++)
            {
                string label = i == 1 ? labels[0] : i == 11 ? labels[1] : new string('a', 120);
                block.Lines.Add(new(i, i, label, label));
            }
            string compact = $"===== Tier 0 (details folded) =====\n    · seq 1-11  ⟦ {labels[3]} ⟧";
            var snapshot = JsonSerializer.Serialize(index);
            var folded = index.Describe(compact.EnumerateRunes().Count());
            Assert.True(folded.EndsWith("\n" + compact, StringComparison.Ordinal),
                $"Folded label differs in case {total}.");
            Assert.Equal(snapshot, JsonSerializer.Serialize(index));
        }
        Assert.Equal(1440, total);
    }
}
