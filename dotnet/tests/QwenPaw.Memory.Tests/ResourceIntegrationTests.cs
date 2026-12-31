namespace QwenPaw.Memory.Tests;

public sealed class ResourceIntegrationTests : ResourceFixture
{
    [Fact]
    public void SettingsCanBeValidatedBeforeApprovingASchedule()
    {
        new AutoResourceOptions().Validate();
        new AutoResourceOptions(HistoryDays: 0, WeeklyWeight: 0, WindowHours: 1).Validate();
        new AutoResourceOptions(HistoryDays: 365, WeeklyWeight: 10, WindowHours: 168).Validate();
        new AutoResourceOptions(Topics: "gold，robotics；semiconductors\nAI").Validate();
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(Topics: new string('a', 97)).Validate());
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(Topics: "password=unsafe-value").Validate());
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(Topics: "password&#61;unsafe-value").Validate());
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(WeeklyWeight: double.NaN).Validate());
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(HistoryDays: 366).Validate());
        Assert.Throws<ArgumentException>(() => new AutoResourceOptions(WindowHours: 0).Validate());
        Assert.Empty(Requests);
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task CachedPdfReplacedWhileModelWorksDoesNotCommitTheReading()
    {
        await PreparePaper();
        await Run();
        var note = await Memory.LoadAsync(PaperNote, Ct);
        var brief = await Memory.LoadAsync(Brief, Ct);
        byte[] replacement = "User replacement"u8.ToArray();
        var service = new MemoryService(Workspace, async (_, token) =>
        {
            await Workspace.WriteBytesAsync(Pdf, replacement, token);
            return "A stale summary.";
        });
        await Assert.ThrowsAsync<MemoryConflictException>(() =>
            Run(options: Approved with { Force = true, UseSummarizer = true }, memory: service));
        Assert.Equal(note.Revision, (await Memory.LoadAsync(PaperNote, Ct)).Revision);
        Assert.Equal(brief.Revision, (await Memory.LoadAsync(Brief, Ct)).Revision);
        Assert.Equal(replacement, await Workspace.ReadBytesAsync(Pdf, Ct));
    }

    [Fact]
    public async Task LocalSearchDigestAndAutoDreamCanUseReadingsWithoutForwardingReceipts()
    {
        await PreparePaper();
        await Run();
        Override = _ => News(Row(7, 120), Row(8, 90000));
        await Finance();
        var hits = await Memory.SearchAsync("synthetic network", cancellationToken: Ct);
        Assert.Contains(hits, h => h.Path == PaperNote);
        Assert.All(hits, h => Assert.DoesNotContain("resource-v1", h.Text));
        var digest = await Memory.ConsolidateAsync(Day, Ct);
        Assert.NotNull(digest);
        Assert.Contains(PaperNote, digest.Links);
        Assert.Contains(Financial, digest.Links);
        Assert.DoesNotContain("resource-v1", digest.Content);
        Assert.DoesNotContain("https://", digest.Content);

        DateOnly modified = DateOnly.FromDateTime(File.GetLastWriteTimeUtc(Path.Combine(Workspace.Root, PaperNote)));
        var dream = await Memory.AutoDreamAsync(modified, cancellationToken: Ct);
        Assert.Empty(dream.Failures);
        Assert.Contains(dream.Changes, e => e.SourcePath == PaperNote);
        Assert.Contains(dream.Changes, e => e.SourcePath == Financial);
        foreach (var entry in dream.Changes)
        {
            var durable = await Memory.LoadAsync(entry.Path, Ct);
            Assert.DoesNotContain("resource-v1", durable.Content);
            Assert.Contains(entry.SourcePath, durable.Links);
        }
    }

    [Theory]
    [InlineData("- [arXiv 2612.01001](https://arxiv.org/abs/2612.01002)")]
    [InlineData("- [CLS 123](https://www.cls.cn/detail/456)")]
    [InlineData("- [CLS 123](https://www.cls.cn.invalid/detail/123)")]
    [InlineData("- [CLS 123](https://www.cls.cn/detail/123?next=example)")]
    [InlineData("> - [CLS 123](https://www.cls.cn/detail/123)")]
    public async Task SourceParserRequiresMatchingCanonicalIdsAndDestinations(string line)
    {
        var note = await Memory.SaveAsync("memory/news.md", line, cancellationToken: Ct);
        Assert.Empty(note.Sources);
    }

    [Fact]
    public async Task ARemovedDayIndexIsRepairedWithoutASecondNetworkCall()
    {
        await PreparePaper();
        await Run();
        string index = Path.Combine(Workspace.Root, "memory/2026-12-31.md");
        File.Delete(index);
        Requests.Clear();
        var result = await Run();
        Assert.True(result.Skipped);
        Assert.Empty(Requests);
        Assert.Contains(Brief, await File.ReadAllTextAsync(index, Ct));
    }

    [Fact]
    public async Task RankedPaperMissingFromTheListRequiresMatchingProviderMetadata()
    {
        await PreparePaper();
        Week = Month = [];
        Ranking = "<a href='/papers/2612.01001'>1</a>";
        Override = uri => uri.AbsolutePath == "/api/papers/" + PaperId
            ? Json(new { id = PaperId, title = "Recovered title", summary = "Indexed." })
            : PaperResponse(uri);
        var report = await Run();
        Assert.Equal(PaperId, Assert.Single(report.Evidence).Id);
        Assert.Single(Requests, u => u.Host == "huggingface.co" && u.AbsolutePath == "/api/papers/" + PaperId);
        Assert.Single(Requests, u => u.Host == "arxiv.org");
    }

    [Fact]
    public async Task RankingCannotSubstituteAnUnrelatedDetailId()
    {
        Week = Month = [];
        Ranking = "<a href='/papers/2612.01001'>1</a>";
        Override = uri => uri.AbsolutePath == "/api/papers/" + PaperId
            ? Json(new { id = "2612.09999", title = "Different paper" })
            : PaperResponse(uri);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run());
        Assert.Empty(Workspace.ListFiles());
        Assert.DoesNotContain(Requests, u => u.Host == "arxiv.org");
    }

    [Fact]
    public async Task MissingMetadataRequestsAreBoundedWithinEachCatalog()
    {
        Week = Month = [];
        Ranking = string.Join("", Enumerable.Range(1, 100).Select(i => $"<a href='/papers/2612.{i:00000}'>X</a>"));
        Override = uri => uri.AbsolutePath.StartsWith("/api/papers/", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) : PaperResponse(uri);
        Assert.True((await Run()).Skipped);
        Assert.Equal(16, Requests.Count(u => u.AbsolutePath.StartsWith("/api/papers/", StringComparison.Ordinal)));
        Assert.DoesNotContain(Requests, u => u.Host == "arxiv.org");
    }
}
