using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static QwenPaw.Memory.ResourceText;

namespace QwenPaw.Memory;

internal sealed record Paper(string Id, string Title, string Abstract, string Authors, DateTimeOffset? PublishedAt,
    int Upvotes, int? WeeklyRank = null, int? MonthlyRank = null);

internal static class PaperCatalog
{
    private static readonly Regex Link = new(
        """href\s*=\s*["'](?:https://(?:huggingface\.co|hf-mirror\.com))?/papers/([0-9]{4}\.[0-9]{4,5})(?:[?#][^"']*)?["']""",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static async Task<Paper[]> SelectAsync(ResourceSource source, DateOnly day, double weeklyWeight,
        HashSet<string> excluded, string[] topics, CancellationToken token)
    {
        DateTime date = day.ToDateTime(TimeOnly.MinValue);
        string week = FormattableString.Invariant($"{ISOWeek.GetYear(date):0000}-W{ISOWeek.GetWeekOfYear(date):00}");
        string month = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        string yesterday = day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var papers = new Dictionary<string, Paper>(StringComparer.Ordinal);
        await CollectAsync("week", week).ConfigureAwait(false);
        await CollectAsync("month", month).ConfigureAwait(false);
        using var daily = await FetchAsync("date", yesterday).ConfigureAwait(false);
        foreach (var item in Entries(daily)) excluded.Add(item.Id);

        static double Score(int? rank) => rank == null ? 0 : 1d / (60 + rank.Value);
        return papers.Values.Where(p => !excluded.Contains(p.Id))
            .OrderByDescending(p => Score(p.MonthlyRank) + weeklyWeight * Score(p.WeeklyRank))
            .ThenByDescending(p => p.Upvotes).ThenBy(p => p.Id, StringComparer.Ordinal).Take(20)
            .OrderByDescending(p => topics.Count(t => p.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.Abstract.Contains(t, StringComparison.OrdinalIgnoreCase))).Take(3).ToArray();

        Task<JsonDocument> FetchAsync(string scope, string period) =>
            source.JsonAsync($"{source.Catalog}/api/daily_papers?{scope}={period}&limit=100", token);

        async Task CollectAsync(string scope, string period)
        {
            using var feed = await FetchAsync(scope, period).ConfigureAwait(false);
            string? page = await source.RankingAsync($"{source.Catalog}/papers/{scope}/{period}", token)
                .ConfigureAwait(false);
            // Never follow HTML links. A numeric ID needs matching catalog metadata before selection.
            var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
            if (page != null)
            {
                foreach (Match match in Link.Matches(page))
                {
                    if (ranks.Count >= 100) break;
                    ranks.TryAdd(match.Groups[1].Value, ranks.Count + 1);
                }
            }

            var items = Entries(feed).ToList();
            var present = items.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string id in ranks.Keys.Where(id => !present.Contains(id)).Take(8))
            {
                if (papers.TryGetValue(id, out var cached))
                {
                    items.Add(cached);
                    continue;
                }
                try
                {
                    using var detail = await source.JsonAsync($"{source.Catalog}/api/papers/{id}", token)
                        .ConfigureAwait(false);
                    var item = Entry(detail.RootElement);
                    if (item?.Id != id) throw new InvalidDataException("A ranked paper and its detail ID differ.");
                    items.Add(item);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // A removed ranking entry is ineligible.
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.Title.Length == 0 || !seen.Add(item.Id)) continue;
                int rank = ranks.GetValueOrDefault(item.Id, ranks.Count + seen.Count);
                var existing = papers.GetValueOrDefault(item.Id) ?? item;
                papers[item.Id] = existing with
                {
                    WeeklyRank = scope == "week" ? rank : existing.WeeklyRank,
                    MonthlyRank = scope == "month" ? rank : existing.MonthlyRank,
                    Abstract = existing.Abstract.Length == 0 ? item.Abstract : existing.Abstract,
                    Authors = existing.Authors.Length == 0 ? item.Authors : existing.Authors,
                    PublishedAt = existing.PublishedAt ?? item.PublishedAt,
                    Upvotes = Math.Max(existing.Upvotes, item.Upvotes)
                };
            }
        }
    }

    private static IEnumerable<Paper> Entries(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 100)
            throw new InvalidDataException("Unexpected paper catalog.");
        foreach (var entry in root.EnumerateArray())
        {
            if (Entry(entry) is Paper item) yield return item;
        }
    }

    private static Paper? Entry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unexpected paper entry.");
        var paper = entry.TryGetProperty("paper", out var nested) ? nested : entry;
        if (paper.ValueKind != JsonValueKind.Object || !paper.TryGetProperty("id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String || idElement.GetString() is not string id ||
            !PaperId.IsMatch(id)) return null;

        string title = Plain(paper, "title", 180);
        if (title.Length == 0) title = Plain(entry, "title", 180);
        string summary = Plain(paper, "summary", 4000);
        if (summary.Length == 0) summary = Plain(entry, "summary", 4000);
        int votes = paper.TryGetProperty("upvotes", out var count) &&
            count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int n) ? Math.Max(0, n) : 0;
        DateTimeOffset? published = paper.TryGetProperty("publishedAt", out var time) &&
            time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var value) ? value : null;
        string authors = "";
        if (paper.TryGetProperty("authors", out var people) && people.ValueKind == JsonValueKind.Array)
            authors = string.Join(", ", people.EnumerateArray().Take(8)
                .Where(e => e.ValueKind == JsonValueKind.Object).Select(e => Plain(e, "name", 64))
                .Where(s => s.Length > 0));
        return new(id, title, summary, authors, published, votes);
    }
}
