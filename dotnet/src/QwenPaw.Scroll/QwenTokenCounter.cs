using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using QwenPaw.Core;

namespace QwenPaw.Scroll;

public interface ITokenCounter
{
    int Count(string text);
    int Count(ChatMessage message);
}

/// <summary>Byte-pair merges and NFC pre-tokenization from the upstream Qwen tokenizer.
/// Provider-specific chat wrappers and image patch sizes remain estimates.</summary>
public sealed partial class QwenTokenCounter : ITokenCounter
{
    private static readonly Lazy<FrozenDictionary<(int, int), int>> Ranks = new(LoadRanks);
    public static QwenTokenCounter Instance { get; } = new();

    [GeneratedRegex(@"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    private static FrozenDictionary<(int, int), int> LoadRanks()
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var ranks = new Dictionary<(int, int), int>();
        var next = 256;
        for (int i = 0; i < 256; i++)
        {
            var code = i is >= 33 and <= 126 or >= 161 and <= 172 or >= 174 and <= 255 ? i : next++;
            ids.Add(((char)code).ToString(), i);
        }
        using var stream = typeof(QwenTokenCounter).Assembly.GetManifestResourceStream("Qwen.merges")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var split = line.IndexOf(' ');
            var left = line[..split];
            var right = line[(split + 1)..];
            var rank = ids.Count;
            ranks.Add((ids[left], ids[right]), rank);
            ids.Add(left + right, rank);
        }
        return ranks.ToFrozenDictionary();
    }

    public int Count(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var normalized = text.Normalize(NormalizationForm.FormC);
        var count = 0;
        foreach (var match in Words().EnumerateMatches(normalized))
        {
            var word = normalized.AsSpan(match.Index, match.Length);
            count += word.Length == 1 && word[0] < 128 ? 1 : CountWord(word);
        }
        return count;
    }

    private static int CountWord(ReadOnlySpan<char> word)
    {
        var ranks = Ranks.Value;
        int n = Encoding.UTF8.GetByteCount(word);
        Span<byte> bytes = n <= 256 ? stackalloc byte[n] : new byte[n];
        Encoding.UTF8.GetBytes(word, bytes);
        if (n <= 64)
        {
            Span<int> tokens = stackalloc int[n];
            for (int i = 0; i < n; i++) tokens[i] = bytes[i];
            while (n > 1)
            {
                int best = int.MaxValue, at = -1;
                for (int i = 0; i < n - 1; i++)
                {
                    if (ranks.TryGetValue((tokens[i], tokens[i + 1]), out int rank) && rank < best)
                        (best, at) = (rank, i);
                }
                if (at < 0) break;
                tokens[at] = best;
                tokens[(at + 2)..n].CopyTo(tokens[(at + 1)..]);
                n--;
            }
            return n;
        }

        // A whole paragraph in some scripts may match a single word. Use a linked
        // sequence and discard superseded heap entries instead of rescanning it.
        var symbols = new int[n];
        var next = new int[n];
        var previous = new int[n];
        var pairs = new PriorityQueue<int, (int Rank, int Position)>();
        void Enqueue(int i)
        {
            if (i >= 0 && next[i] < n && ranks.TryGetValue((symbols[i], symbols[next[i]]), out var rank))
                pairs.Enqueue(i, (rank, i));
        }
        for (int i = n - 1; i >= 0; i--)
        {
            symbols[i] = bytes[i];
            next[i] = i + 1;
            previous[i] = i - 1;
            Enqueue(i);
        }
        int count = n;
        while (pairs.TryDequeue(out var i, out var pair))
        {
            int j = next[i];
            if (j >= n || !ranks.TryGetValue((symbols[i], symbols[j]), out var rank) || rank != pair.Rank) continue;
            symbols[i] = rank;
            next[i] = next[j];
            next[j] = n;
            if (next[i] < n) previous[next[i]] = i;
            Enqueue(previous[i]);
            Enqueue(i);
            count--;
        }
        return count;
    }

    public int Count(ChatMessage message) =>
        5 + Count(message.Text) + Count(message.Reasoning ?? "") + Count(message.ToolName ?? "") +
        (message.ToolCalls?.Sum(c => 8 + Count(c.Name) + Count(c.Arguments)) ?? 0) +
        (message.Attachments?.Sum(a => a.MediaType.StartsWith("image/", StringComparison.Ordinal)
            ? 1024 : Math.Max(1, a.DataBase64.Length / 4)) ?? 0);
}
