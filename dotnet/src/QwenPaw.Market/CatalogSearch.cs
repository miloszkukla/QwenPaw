using System.Text.Json;

namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    public static IReadOnlyList<string> Providers { get; } = Array.AsReadOnly(["qwenpaw", "modelscope", "clawhub"]);

    public static IReadOnlyList<MarketCategory> Categories { get; } = Array.AsReadOnly<MarketCategory>(
    [
        new("app", "Apps", "应用"),
        new("engineering-development", "Engineering", "工程开发"),
        new("data-research", "Data & Research", "数据研究"),
        new("document-office", "Docs & Office", "文档办公"),
        new("design-creation", "Design", "设计创作"),
        new("automation-integration", "Automation", "自动化集成"),
        new("product-management", "Product", "产品管理"),
        new("marketing-growth", "Marketing", "营销增长"),
        new("security-compliance", "Security", "安全合规"),
        new("education-knowledge", "Education", "教育知识"),
        new("plugin-development", "Plugin Dev", "Plugin 开发"),
        new("skills-management", "Skills", "Skills 管理"),
        new("others", "Others", "其它")
    ]);

    public async Task<MarketPage> SearchAsync(string query = "", string source = "qwenpaw", int page = 1,
        int limit = 20, string? category = null, string language = "en", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string origin = Origin(source);
        if (page is < 1 or > 1000 || source == "clawhub" && page > 50)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (limit is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(limit));
        query = query.Trim();
        if (query.Length > 512 || query.Any(char.IsControl))
            throw new ArgumentException("Use a single-line search of up to 512 characters.", nameof(query));

        bool chinese = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var tab = Categories.SingleOrDefault(x => x.Id == category);
        string? native = source switch
        {
            "qwenpaw" => tab?.Id.Replace('-', ' '),
            "modelscope" => tab?.Id switch
            {
                "engineering-development" => "developer-tools",
                "marketing-growth" => "marketing-seo",
                "skills-management" => "skill-management",
                "others" => "other",
                _ => null
            },
            _ => null
        };
        if (native == null && tab != null)
        {
            string term = chinese ? tab.Chinese : tab.Id.Replace('-', ' ');
            if (tab.Id == "app")
                term += " PawApp";
            query = $"{query} {term}".Trim();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        if (source == "clawhub")
            return MarkInstalled(await SearchClawHubAsync(query, page, limit, timeout.Token).ConfigureAwait(false));

        string url = $"{origin}/openapi/v1/skills?page_size={limit}&page_number={page}" +
            Argument("search", query) + Argument(source == "qwenpaw" ? "category" : "filter.category", native);
        using var json = await GetJsonAsync(url, timeout.Token).ConfigureAwait(false);
        var root = json.RootElement;
        var data = Field(root, "data");
        var skills = Field(data, "skills");
        if (Field(root, "success").ValueKind is not (JsonValueKind.True or JsonValueKind.Undefined) ||
            skills.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The catalog did not return a skill list.");

        var results = new List<MarketItem>();
        var seen = new HashSet<string>();
        foreach (var skill in skills.EnumerateArray())
        {
            string slug = Value(skill, "id");
            string version = Value(skill, "version");
            string hash = Value(skill, "sha256");
            if (!ValidSlug(source, slug) || !ValidVersion(version) || !ValidHash(hash) || !seen.Add(slug))
                continue;
            var locales = Field(skill, "locales");
            string Localized(string key) => First(Value(Field(locales, chinese ? "zh" : "en"), key),
                Value(Field(locales, chinese ? "en" : "zh"), key), Value(skill, key));
            string author = First(Value(skill, "developer"), Value(skill, "owner"));
            if (author == "" && slug.Contains('/'))
                author = slug.Split('/')[0].TrimStart('@');
            results.Add(new(source, slug, First(Value(skill, "display_name"), slug), Localized("description"),
                version, author, $"{origin}/skills/{slug}", hash, Localized("category")));
            if (results.Count == limit)
                break;
        }

        var rawTotal = Field(data, "total");
        int? total = rawTotal.ValueKind == JsonValueKind.Number && rawTotal.TryGetInt32(out int n) && n >= 0 ? n : null;
        bool more = total.HasValue ? page * limit < total.Value : skills.GetArrayLength() >= limit;
        return MarkInstalled(new(results, more, total, source));
    }

    private MarketPage MarkInstalled(MarketPage page)
    {
        var installed = ListInstalled().Where(x => x.Managed && x.Source == page.Source).ToLookup(x => x.Slug);
        return page with
        {
            Results = page.Results.Select(item =>
            {
                var current = installed[item.Slug].FirstOrDefault();
                if (current == null)
                    return item;
                bool changed = item.Sha256.Length != 0 && !item.Sha256.Equals(current.Sha256, StringComparison.OrdinalIgnoreCase);
                int? order = CompareVersions(item.Version, current.Version);
                bool newer = order > 0 || (order is 0 or null && changed);
                return item with { Installed = true, UpdateAvailable = !current.Modified && newer };
            }).ToArray()
        };
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string Value(JsonElement element, string key)
    {
        var property = Field(element, key);
        bool identity = key is "id" or "slug" or "version" or "sha256" or "handle" or "ownerHandle";
        if (identity && property.ValueKind is not (JsonValueKind.String or JsonValueKind.Undefined))
            throw new InvalidDataException("A catalog identifier, version or checksum is not text.");
        string text = property.ValueKind == JsonValueKind.String ? property.GetString()! : "";
        if (text.Length > 16 * 1024 || text.Any(Scanner.IsHidden) ||
            text.Any(c => char.IsControl(c) && (identity || c is not ('\t' or '\r' or '\n'))) ||
            identity && text != text.Trim())
            throw new InvalidDataException("Invalid catalog metadata or unsafe characters.");
        return text.Trim();
    }

    private static string First(params string[] values) => values.FirstOrDefault(x => x.Length != 0) ?? "";
}
