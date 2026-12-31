using System.Net;
using System.Security.Cryptography;

namespace QwenPaw.Market.Tests;

public sealed class CatalogTests : MarketFixture
{
    [Fact]
    public async Task RemoteCatalogIsOptInAndCannotReuseModelAuthentication()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Market.SearchAsync(cancellationToken: Ct));
        var item = new MarketItem("qwenpaw", "@team/notebook", "Notes");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Market.PreviewAsync(item, Ct));

        var handler = new Catalog(_ => Ok("{}"));
        using var http = new HttpClient(handler);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "example");
        var market = new SkillMarket(Workspace, http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => market.SearchAsync(cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => market.PreviewAsync(item, Ct));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task QwenPawSearchMapsLocalizedFieldsAndOnlyDownloadsTheSelectedPackage()
    {
        byte[] zip = Zip(("release/SKILL.md", Instructions()));
        string hash = Convert.ToHexString(SHA256.HashData(zip));
        string json = $$$"""
            {"success":true,"data":{"total":25,"skills":[{
              "id":"@team/notebook","display_name":"Notes","version":"1.0","developer":"Publisher",
              "sha256":"{{{hash}}}","details_url":"https://unrelated.invalid/x",
              "locales":{"zh":{"description":"笔记","category":"文档办公"},"en":{"description":"Notes app"}}
            }]}}
            """;
        var handler = new Catalog(uri => uri.AbsolutePath.EndsWith("/skills") ? Ok(json) : Ok(zip));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        var page = await market.SearchAsync("a&b", page: 2, limit: 10, category: "document-office",
            language: "zh-CN", cancellationToken: Ct);
        Assert.True(page.HasMore);
        Assert.Equal(25, page.Total);
        Assert.Equal("https://platform.agentscope.io/openapi/v1/skills?page_size=10&page_number=2&search=a%26b&category=document%20office",
            Assert.Single(handler.Requests).AbsoluteUri);
        var item = Assert.Single(page.Results);
        Assert.False(item.Installed);
        Assert.Equal("笔记", item.Description);
        Assert.Equal("文档办公", item.Category);
        Assert.Equal("Publisher", item.Author);
        Assert.Equal("https://platform.agentscope.io/skills/@team/notebook", item.SourceUrl);
        var preview = await market.PreviewAsync(item with { SourceUrl = "http://localhost:9000/private" }, Ct);
        Assert.Equal("https://platform.agentscope.io/skills/@team/notebook/archive/zip/1.0", handler.Requests[1].AbsoluteUri);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));

        var installed = market.Install(preview);
        Assert.Equal(hash, installed.Sha256);
        Assert.False(installed.Enabled);
        var again = Assert.Single((await market.SearchAsync(cancellationToken: Ct)).Results);
        Assert.True(again.Installed);
        Assert.False(again.UpdateAvailable);
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions("2")));
    }

    [Fact]
    public async Task ModelScopeUsesNativeFiltersAndTracksUpdatesByPublisherAndSlug()
    {
        string version = "1.0";
        var handler = new Catalog(uri => uri.AbsolutePath.EndsWith("/skills")
            ? Ok($$$"""
                {"data":{"skills":[{"id":"@team/notebook","version":"{{{version}}}"},
                                   {"id":"@other/notebook","version":"9.0"}],"total":2}}
                """)
            : Ok(Zip(("bundle/SKILL.md", Instructions(uri.Segments[^1])))));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        var page = await market.SearchAsync(source: "modelscope", category: "engineering-development", cancellationToken: Ct);
        Assert.Contains("filter.category=developer-tools", handler.Requests[0].Query);
        var chosen = page.Results[0];
        Assert.Equal("team", chosen.Author);
        market.Install(await market.PreviewAsync(chosen, Ct));
        Assert.Equal("https://www.modelscope.cn/skills/@team/notebook/archive/zip/1.0", handler.Requests[1].AbsoluteUri);
        version = "1.1";
        var updates = await market.SearchAsync(source: "modelscope", cancellationToken: Ct);
        Assert.True(updates.Results[0].UpdateAvailable);
        Assert.False(updates.Results[1].Installed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => market.PreviewAsync(updates.Results[1], Ct));
        var updated = market.Update(await market.PreviewAsync(updates.Results[0], Ct));
        Assert.Equal("1.1", updated.Version);
        Assert.False(updated.Enabled);
    }

    [Fact]
    public async Task QwenPawDetailPagesUseTheUuidDownloadRoute()
    {
        var handler = new Catalog(_ => Ok(Zip(("SKILL.md", Instructions()))));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        const string slug = "083c1e49-ab11-42c6-8945-57234d54cf87";
        var preview = await market.PreviewAsync(new MarketItem("qwenpaw", slug, "Notes"), Ct);
        Assert.Equal($"/api/v1/skills/{slug}/download", Assert.Single(handler.Requests).AbsolutePath);
        Assert.Contains(preview.Warnings, x => x.Contains("checksum"));
    }

    [Fact]
    public async Task TrendingFiltersOtherSourcesBeforePagingAndPinsClawHubOwner()
    {
        var handler = new Catalog(uri => uri.AbsolutePath.EndsWith("/file") ? Ok(Instructions())
            : uri.Query.Contains("cursor=")
                ? Ok("""{"items":[{"source":"clawhub","canonicalUrl":"https://clawhub.ai/owner/skills/notebook","displayName":"Notebook"}]}""")
                : Ok("""{"items":[{"source":"skills.sh","slug":"irrelevant"},{"source":"clawhub","canonicalUrl":"/first/book"}],"nextCursor":"abc+="}"""));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        var page = await market.SearchAsync(source: "clawhub", page: 2, limit: 1, cancellationToken: Ct);
        Assert.Null(page.Total);
        Assert.False(page.HasMore);
        Assert.Contains("cursor=abc%2B%3D", handler.Requests[1].AbsoluteUri);
        var item = Assert.Single(page.Results);
        Assert.Equal("owner/notebook", item.Slug);
        var preview = await market.PreviewAsync(item, Ct);
        Assert.Equal("https://clawhub.ai/api/v1/skills/notebook/file?path=SKILL.md&owner=owner", handler.Requests[2].AbsoluteUri);
        Assert.Equal(Instructions(), preview.Markdown);
        Assert.Contains(preview.Warnings, x => x.Contains("SKILL.md only"));
    }

    [Fact]
    public async Task ClawHubSearchUsesCategoryFallbackAndChecksCanonicalLinks()
    {
        var handler = new Catalog(_ => Ok("""
            {"results":[{"slug":"notebook","owner":{"handle":"owner","displayName":"Publisher"},"version":"1.2"},
                        {"slug":"bad","canonicalUrl":"https://unexpected.invalid/bad"}]}
            """));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        var page = await market.SearchAsync(source: "clawhub", category: "document-office", cancellationToken: Ct);
        Assert.Contains("/api/v1/search?q=document%20office", Assert.Single(handler.Requests).AbsoluteUri);
        Assert.Equal(1, page.Total);
        var item = Assert.Single(page.Results);
        Assert.Equal("owner/notebook", item.Slug);
        Assert.Equal("Publisher", item.Author);
    }

    [Theory]
    [InlineData("../skill")]
    [InlineData("@org/../name")]
    [InlineData("@org/skill#frag")]
    [InlineData("@org/%2e%2e")]
    [InlineData("https://bad.invalid")]
    [InlineData("@org/name?owner=another")]
    public async Task MalformedSlugCannotControlRequestTarget(string slug)
    {
        var handler = new Catalog(_ => Ok("{}"));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            market.PreviewAsync(new MarketItem("qwenpaw", slug, "Notes"), Ct));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MismatchedHashesVersionsAndOversizedResponsesNeverInstall()
    {
        byte[] data = Zip(("SKILL.md", Instructions()));
        var handler = new Catalog(_ => Ok(data));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        var item = new MarketItem("qwenpaw", "@team/notebook", "Notes");
        await Assert.ThrowsAsync<InvalidDataException>(() => market.PreviewAsync(item with { Sha256 = new string('a', 64) }, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => market.PreviewAsync(item with { Version = "2.0" }, Ct));
        data = new byte[8 * 1024 * 1024 + 1];
        await Assert.ThrowsAsync<InvalidDataException>(() => market.PreviewAsync(item, Ct));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));
    }

    [Theory]
    [InlineData("not a catalog")]
    [InlineData("""{"success":false,"data":{"skills":[]}}""")]
    [InlineData("""{"data":{"skills":[],"skills":[]}}""")]
    [InlineData("""{"data":{"skills":{}}}""")]
    public async Task RejectsMalformedCatalogEnvelopes(string response)
    {
        using var http = new HttpClient(new Catalog(_ => Ok(response)));
        var market = new SkillMarket(Workspace, http);
        await Assert.ThrowsAsync<InvalidDataException>(() => market.SearchAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task NoRedirectsOrOutOfRangeQueries()
    {
        var handler = new Catalog(_ => new HttpResponseMessage(HttpStatusCode.Redirect));
        using var http = new HttpClient(handler);
        var market = new SkillMarket(Workspace, http);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => market.SearchAsync(page: 0, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => market.SearchAsync(limit: 51, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => market.SearchAsync(source: "unknown", cancellationToken: Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            market.SearchAsync(cancellationToken: new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<HttpRequestException>(() => market.SearchAsync(cancellationToken: Ct));
        Assert.Single(handler.Requests);
    }
}
