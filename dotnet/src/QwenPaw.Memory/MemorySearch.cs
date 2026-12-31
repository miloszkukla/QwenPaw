using System.Text;
using System.Text.RegularExpressions;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private static readonly Regex TokenPattern = new(@"[\p{L}\p{N}]+", RegexOptions.NonBacktracking);
    private sealed record IndexedNote(MemoryDocument Document, IReadOnlyList<Passage> Passages);

    private sealed class Passage(MemoryDocument note, int first, int last, string text, string indexedText)
    {
        public MemoryDocument Note { get; } = note;
        public int First { get; } = first;
        public int Last { get; } = last;
        public string Text { get; } = text;
        public string IndexedText { get; } = indexedText;
        public string CacheKey { get; } = Revision(indexedText);
        public Dictionary<string, int> Terms { get; } = Tokens(indexedText).CountBy(t => t).ToDictionary();
        public int Length => Terms.Values.Sum();
    }

    private static IEnumerable<string> Tokens(string text)
    {
        foreach (Match match in TokenPattern.Matches(text.ToLowerInvariant()))
        {
            string word = match.Value;
            if (word.Length > 1 && word.Any(c => c is >= '\u3040' and <= '\u9fff'))
            {
                for (int i = 0; i + 1 < word.Length; i++)
                    yield return word.Substring(i, 2);
            }
            else if (word.Length <= 80)
                yield return word;
        }
    }

    private static IReadOnlyList<Passage> Chunk(MemoryDocument document)
    {
        const int size = 1400;
        var lines = Lines(document.Content);
        var chunks = new List<Passage>();
        var section = new string[6];
        var buffer = new StringBuilder();
        bool fenced = false;
        int first = 0, last = 0;
        void Flush()
        {
            if (buffer.Length == 0)
                return;
            var headings = section.Where(s => !string.IsNullOrEmpty(s) && s != document.Name);
            string body = buffer.ToString().TrimEnd();
            string breadcrumb = string.Join(" / ", headings);
            string text = breadcrumb.Length == 0 ? body : breadcrumb + "\n" + body;
            string indexed = $"{document.Name}\n{string.Join(' ', document.Tags.Take(32))}\n{text}";
            chunks.Add(new Passage(document, first, last, text, indexed));
            buffer.Clear();
        }

        for (int i = BodyStart(lines); i < lines.Length; i++)
        {
            if (chunks.Count >= 512)
                break;
            string line = lines[i];
            string trimmed = line.Trim();
            if (IsFence(trimmed))
                fenced = !fenced;
            if (!fenced)
            {
                if (trimmed.StartsWith("<!--", StringComparison.Ordinal) || trimmed.Contains("qwenpaw://chat/", StringComparison.Ordinal))
                    continue;
                int level = trimmed.Length - trimmed.TrimStart('#').Length;
                if (level is >= 1 and <= 6 && trimmed.Length > level && trimmed[level] == ' ')
                {
                    Flush();
                    section[level - 1] = Clip(trimmed[(level + 1)..], 200);
                    Array.Clear(section, level, section.Length - level);
                    continue;
                }
            }

            if (trimmed.Length == 0)
            {
                if (buffer.Length > size / 2)
                    Flush();
                continue;
            }

            if (buffer.Length + line.Length > size)
                Flush();
            while (line.Length > size)
            {
                int split = char.IsHighSurrogate(line[size - 1]) ? size - 1 : size;
                first = last = i + 1;
                buffer.Append(line.AsSpan(0, split));
                Flush();
                line = line[split..];
            }
            if (buffer.Length == 0)
                first = i + 1;
            last = i + 1;
            buffer.AppendLine(line);
        }
        Flush();
        return chunks;
    }

    public Task<IReadOnlyList<MemoryHit>> SearchAsync(string query, int limit = 5,
        IReadOnlyList<string>? tags = null, CancellationToken cancellationToken = default) =>
        SearchScopedAsync(query, limit, tags, null, cancellationToken);

    /// <summary>Restrict retrieval and optional embedding to a digest category or to all durable topics.</summary>
    public Task<IReadOnlyList<MemoryHit>> SearchDigestAsync(string query, string? category = null, int limit = 5,
        CancellationToken cancellationToken = default)
    {
        if (category != null && !Category(category))
            throw new ArgumentException("Choose personal, procedure or wiki.", nameof(category));
        return SearchScopedAsync(query, limit, null, path => IsDigest(path, category), cancellationToken);
    }

    private async Task<IReadOnlyList<MemoryHit>> SearchScopedAsync(string query, int limit,
        IReadOnlyList<string>? tags, Func<string, bool>? scope, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        string phrase = Clip(query.Trim(), 2000);
        if (WorkspaceService.ContainsCredentials(phrase))
            return [];

        var corpus = await CorpusAsync(cancellationToken, scope).ConfigureAwait(false);
        var passages = corpus.Where(n => tags is not { Count: > 0 } ||
                n.Document.Tags.Intersect(tags, StringComparer.OrdinalIgnoreCase).Any())
            .SelectMany(n => n.Passages).ToArray();
        if (passages.Length == 0)
            return [];

        var keyword = KeywordRanks(phrase, passages, cancellationToken);
        var semantic = embed == null ? [] :
            await SemanticRanksAsync(phrase, passages, keyword, cancellationToken).ConfigureAwait(false);

        // Reciprocal rank fusion combines rank positions rather than comparing
        // raw BM25 values with cosine similarities on a different scale.
        double Rank(Passage p) =>
            ((keyword.TryGetValue(p, out int a) ? 61d / (60 + a) : 0) +
             (semantic.TryGetValue(p, out int b) ? 61d / (60 + b) : 0)) /
            (keyword.Count > 0 && semantic.Count > 0 ? 2 : 1);

        return keyword.Keys.Union(semantic.Keys).Select(p => (Passage: p, Score: Rank(p)))
            .OrderByDescending(item => item.Score).ThenBy(item => item.Passage.Note.Path, StringComparer.Ordinal)
            .ThenBy(item => item.Passage.First).Take(Math.Clamp(limit, 1, 100))
            .Select(item =>
            {
                var p = item.Passage;
                return new MemoryHit(p.Note.Path, p.Note.Name, p.First, p.Last, p.Text, item.Score, p.Note.Tags,
                    Incoming(corpus, p.Note.Path), p.Note.Links, keyword.TryGetValue(p, out int a) ? a : null,
                    semantic.TryGetValue(p, out int b) ? b : null);
            }).ToArray();
    }

    private static Dictionary<Passage, int> KeywordRanks(string query, Passage[] passages, CancellationToken token)
    {
        string[] terms = Tokens(query).Distinct().Take(48).ToArray();
        double average = Math.Max(1, passages.Average(p => p.Length));
        var inverse = new Dictionary<string, double>();
        foreach (string term in terms)
        {
            token.ThrowIfCancellationRequested();
            int documents = passages.Count(p => p.Terms.ContainsKey(term));
            inverse[term] = Math.Log(1 + (passages.Length - documents + 0.5) / (documents + 0.5));
        }

        double Score(Passage p)
        {
            token.ThrowIfCancellationRequested();
            double norm = 1.2 * (0.25 + 0.75 * p.Length / average);
            double score = 0;
            foreach (string term in terms)
                if (p.Terms.TryGetValue(term, out int count))
                    score += inverse[term] * (count * 2.2) / (count + norm);
            if (p.IndexedText.Contains(query, StringComparison.OrdinalIgnoreCase))
                score += 1;
            return score;
        }

        return passages.Select(p => (Passage: p, Score: Score(p))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).Select((item, index) => (item.Passage, Rank: index + 1))
            .ToDictionary(item => item.Passage, item => item.Rank);
    }

    public string? LastEmbeddingWarning { get; private set; }

    private async Task<Dictionary<Passage, int>> SemanticRanksAsync(string phrase, Passage[] passages,
        Dictionary<Passage, int> keywords, CancellationToken token)
    {
        await embeddingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            LastEmbeddingWarning = null;
            var query = UnitVector(await embed!(phrase, token).ConfigureAwait(false));
            var scores = new List<(Passage Passage, double Score)>();
            int remaining = 32; // Limit cold-start model calls per search.
            foreach (var passage in keywords.Keys.Concat(passages).Distinct())
            {
                token.ThrowIfCancellationRequested();
                if (!vectors.TryGetValue(passage.CacheKey, out var vector))
                {
                    if (remaining == 0)
                        continue;
                    remaining--;
                    vector = UnitVector(await embed(passage.IndexedText, token).ConfigureAwait(false));
                    if (vectors.Count >= 2048)
                        vectors.Clear();
                    vectors[passage.CacheKey] = vector;
                }
                if (vector.Length != query.Length)
                {
                    vectors.Clear();
                    throw new InvalidDataException("Embedding dimensions changed.");
                }

                double cosine = 0;
                for (int i = 0; i < vector.Length; i++)
                    cosine += vector[i] * query[i];
                if (cosine > 0.05)
                    scores.Add((passage, cosine));
            }

            return scores.OrderByDescending(x => x.Score).Select((item, index) => (item.Passage, Rank: index + 1))
                .ToDictionary(item => item.Passage, item => item.Rank);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TimeoutException
                                      or InvalidOperationException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            LastEmbeddingWarning = "Embedding search was unavailable. Results use local keyword ranking.";
            return [];
        }
        finally
        {
            embeddingGate.Release();
        }
    }

    private static float[] UnitVector(float[] vector)
    {
        if (vector == null || vector.Length is 0 or > 8192)
            throw new InvalidDataException("Invalid embedding size.");
        double length = Math.Sqrt(vector.Sum(v => (double)v * v));
        if (!double.IsFinite(length) || length == 0)
            throw new InvalidDataException("Invalid embedding values.");
        return vector.Select(v => (float)(v / length)).ToArray();
    }
}
