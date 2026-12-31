using System.Net;
using System.Text.Json;

namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    private const string QwenPawBase = "https://platform.agentscope.io";
    private const string ModelScopeBase = "https://www.modelscope.cn";
    private const string ClawHubBase = "https://clawhub.ai";

    public static HttpClient CreateCatalogClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private static string Origin(string source) => source switch
    {
        "qwenpaw" => QwenPawBase,
        "modelscope" => ModelScopeBase,
        "clawhub" => ClawHubBase,
        _ => throw new ArgumentException("Choose qwenpaw, modelscope or clawhub.", nameof(source))
    };

    private static bool ValidId(string value) => value.Length is > 0 and <= 128 &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && !value.EndsWith('.');

    private static bool ValidVersion(string version) => version.Length == 0 ||
        version.Length <= 96 && char.IsAsciiLetterOrDigit(version[0]) &&
        version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    private static bool ValidSlug(string source, string slug)
    {
        string[] fields = slug.Split('/');
        if (fields.Length == 1)
            return source == "clawhub" ? ValidId(slug) : source == "qwenpaw" && Guid.TryParseExact(slug, "D", out _);
        if (fields.Length != 2 || !ValidId(fields[1]))
            return false;
        string owner = fields[0];
        return ValidId(owner) || source != "clawhub" && owner.StartsWith('@') && ValidId(owner[1..]);
    }

    private static bool ValidHash(string hash) => hash.Length == 0 || hash.Length == 64 && hash.All(char.IsAsciiHexDigit);

    private static string Argument(string name, string? value) =>
        string.IsNullOrEmpty(value) ? "" : $"&{name}={Uri.EscapeDataString(value)}";

    private async Task<byte[]> GetAsync(string url, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (http == null)
            throw new InvalidOperationException("Remote skill catalogs are disabled. Supply a dedicated catalog client to opt in.");
        if (http.DefaultRequestHeaders.Any(h => h.Key is not ("User-Agent" or "Accept" or "Accept-Encoding" or "Accept-Language")))
            throw new InvalidOperationException("Use a dedicated catalog client without credentials or custom headers.");

        var destination = new Uri(url, UriKind.Absolute);
        using var request = new HttpRequestMessage(HttpMethod.Get, destination);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is Uri actual && actual != destination)
            throw new InvalidDataException("A catalog response was redirected.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("The catalog response exceeds its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await ReadLimitedAsync(stream, limit, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        byte[] data = await GetAsync(url, 2 * 1024 * 1024, token).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The catalog returned invalid JSON.", ex);
        }
    }

    public async Task<SkillPreview> PreviewAsync(MarketItem item, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string origin = Origin(item.Source);
        if (!ValidSlug(item.Source, item.Slug) || !ValidVersion(item.Version) || !ValidHash(item.Sha256))
            throw new InvalidDataException("Invalid package identity, version or SHA-256.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        // Reconstruct requests from the known provider and validated identifiers.
        // A catalog-supplied link is display-only, never a download destination.
        if (item.Source == "clawhub")
        {
            string[] parts = item.Slug.Split('/');
            string url = $"{origin}/api/v1/skills/{parts[^1]}/file?path=SKILL.md" +
                Argument("owner", parts.Length == 2 ? parts[0] : null) + Argument("version", item.Version);
            byte[] instructions = await GetAsync(url, MaxInstructionBytes, timeout.Token).ConfigureAwait(false);
            return Review(Text(instructions), Digest(instructions), ["SKILL.md"],
                ["ClawHub imports include SKILL.md only. Other package files are unavailable."], item);
        }

        string branch = item.Version.Length == 0 ? "master" : Uri.EscapeDataString(item.Version);
        string archive = item.Slug.Contains('/')
            ? $"{origin}/skills/{item.Slug}/archive/zip/{branch}"
            : $"{origin}/api/v1/skills/{item.Slug}/download";
        byte[] data = await GetAsync(archive, MaxPackageBytes, timeout.Token).ConfigureAwait(false);
        return ReadArchive(data, item, timeout.Token);
    }
}
