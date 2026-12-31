using System.Text.Json;

namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    private async Task<MarketPage> SearchClawHubAsync(string query, int page, int limit, CancellationToken token)
    {
        bool trending = query.Length == 0;
        var found = new Dictionary<string, MarketItem>();
        string cursor = "";
        var cursors = new HashSet<string>();
        // The trending feed mixes sources and uses cursors. Filter before taking a numbered page.
        do
        {
            string url = trending
                ? $"{ClawHubBase}/api/v1/trending?kind=skills&limit=100" + Argument("cursor", cursor)
                : $"{ClawHubBase}/api/v1/search?q={Uri.EscapeDataString(query)}&limit=500";
            using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
            var root = json.RootElement;
            var items = root.ValueKind == JsonValueKind.Array ? root :
                new[] { "items", "skills", "results", "data" }.Select(k => Field(root, k))
                    .FirstOrDefault(x => x.ValueKind == JsonValueKind.Array);
            if (items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("ClawHub did not return a skill list.");

            foreach (var item in items.EnumerateArray())
            {
                if (trending && Value(item, "source") != "clawhub")
                    continue;
                if (ClawHubItem(item) is { } result)
                    found.TryAdd(result.Slug, result);
                if (found.Count >= (trending ? page * limit + 1 : 500))
                    break;
            }
            cursor = trending ? Value(root, "nextCursor") : "";
            if (cursor.Length > 1024 || cursor.Length > 0 && (!cursors.Add(cursor) || cursors.Count > 50))
                throw new InvalidDataException("ClawHub pagination is invalid or exceeds 50 requests.");
        }
        while (found.Count <= page * limit && cursor.Length > 0);
        return new(found.Values.Skip((page - 1) * limit).Take(limit).ToArray(),
            found.Count > page * limit, trending ? null : found.Count, "clawhub");
    }

    private static MarketItem? ClawHubItem(JsonElement item)
    {
        string slug = Value(item, "slug");
        var publisher = Field(item, "publisher");
        var owner = Field(item, "owner");
        string handle = First(Value(owner, "handle"), Value(publisher, "handle"), Value(item, "ownerHandle"));
        string canonical = First(Value(item, "canonicalUrl"), Value(item, "url"));
        if (canonical != "")
        {
            if (!Uri.TryCreate(new Uri(ClawHubBase), canonical, out var link) ||
                link.GetLeftPart(UriPartial.Authority) != ClawHubBase || link.UserInfo.Length != 0)
                return null;
            var parts = link.AbsolutePath.Trim('/').Split('/');
            if (parts.Length == 3 && parts[1] == "skills" || parts.Length == 2 && parts[0] != "skills")
            {
                if (handle.Length != 0 && handle != parts[0])
                    return null;
                handle = parts[0];
            }
            else if (parts.Length > 2)
                return null;
            if (slug != "" && slug != parts[^1])
                return null;
            slug = parts[^1];
        }
        if (handle != "")
            slug = $"{handle}/{slug}";
        string version = Value(item, "version");
        if (!ValidSlug("clawhub", slug) || !ValidVersion(version))
            return null;
        string sourceUrl = slug.Contains('/') ? $"{ClawHubBase}/{slug.Replace("/", "/skills/")}" : $"{ClawHubBase}/{slug}";
        return new("clawhub", slug, First(Value(item, "displayName"), Value(item, "name"), slug),
            First(Value(item, "description"), Value(item, "summary")), version,
            First(Value(owner, "displayName"), Value(publisher, "displayName"), handle), sourceUrl);
    }
}
