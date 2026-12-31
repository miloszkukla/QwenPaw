using System.Net;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public sealed class DailyPaperTests : ResourceFixture
{
    [Fact]
    public async Task RankingCombinesCatalogsAndExcludesYesterdayAndPriorFrontMatter()
    {
        await PreparePaper();
        const string recent = "2612.01003";
        const string yesterday = "2612.01004";
        await Workspace.WriteTextAsync("memory/2026-12-29/read.md",
            $"---\narxiv_id: \"{recent}\"\n---\nPrior reading.", Ct);
        await Workspace.WriteTextAsync("memory/2026-11-29/old.md",
            $"---\narxiv_id: {PaperId}\n---\nOlder reading.", Ct);
        Week = ["2612.01002", recent, yesterday, PaperId, PaperId];
        Month = [recent, yesterday, "2612.01005", PaperId];
        Yesterday = [yesterday];
        var result = await Run();
        Assert.False(result.Skipped);
        Assert.Equal(Brief, result.DigestPath);
        Assert.Equal([PaperId, "2612.01005", "2612.01002"], result.Evidence.Select(e => e.Id));
        Assert.Equal(4, result.Changes.Count);
        Assert.Equal(8, Requests.Count);
        Assert.Equal(3, Requests.Count(r => r.Host == "arxiv.org"));
        var first = result.Evidence[0];
        Assert.Equal(Pdf, first.PdfPath);
        Assert.Equal(PaperNote, first.NotePath);
        Assert.Equal("https://arxiv.org/abs/" + PaperId, first.SourceUrl);
        Assert.Equal("https://huggingface.co/papers/" + PaperId, first.CatalogUrl);
        Assert.Equal(ResourceText.Hash(PaperBytes!), first.Sha256);
        Assert.Equal(PaperBytes, await Workspace.ReadBytesAsync(Pdf, Ct));

        var note = await Memory.LoadAsync(PaperNote, Ct);
        Assert.Contains("synthetic network", note.Content);
        Assert.Contains("Example", note.Content);
        Assert.Contains(first.SourceUrl, note.Sources);
        Assert.Equal(["daily-paper"], note.Tags);
        Assert.Contains(Brief, await Memory.BacklinksAsync(PaperNote, Ct));
        var index = await Memory.LoadAsync("memory/2026-12-31.md", Ct);
        Assert.Contains(Brief, index.Links);
        Assert.Contains(PaperNote, index.Links);
        var restarted = new MemoryService(new WorkspaceService(Workspace.Root));
        Assert.Equal(result.Evidence, await restarted.ResourceEvidenceAsync(Brief, Ct));
        Assert.Equal([first], await restarted.ResourceEvidenceAsync(PaperNote, Ct));
        Override = _ => throw new InvalidOperationException("No network on a complete rerun.");
        var rerun = await Run(memory: restarted);
        Assert.True(rerun.Skipped);
        Assert.Empty(rerun.Changes);
        Assert.Equal(result.Evidence, rerun.Evidence);
    }

    [Fact]
    public async Task MirrorHtmlAndTopicPreferenceSelectOnlyRankedNumericIds()
    {
        await PreparePaper();
        Week = Month = [PaperId, "2612.01002", "2612.01003", "2612.01004",
            "2612.00001/../malicious", "../outside", "https://example.invalid", "2612.abcde"];
        Ranking = "<a href='/papers/2612.01004'>top</a><a href='/papers/2612.01003'>next</a>" +
            "<a href='https://unapproved.invalid/papers/2600.99999'>ignored</a>";
        var result = await Run(options: Approved with { UseHfMirror = true, Topics = PaperId });
        Assert.Equal([PaperId, "2612.01004", "2612.01003"], result.Evidence.Select(e => e.Id));
        Assert.All(result.Evidence, e => Assert.StartsWith("https://hf-mirror.com/papers/", e.CatalogUrl));
        Assert.All(Requests, u => Assert.True(u.Host is "hf-mirror.com" or "arxiv.org"));
        Assert.DoesNotContain("unapproved.invalid", (await Memory.LoadAsync(Brief, Ct)).Content);
    }

    [Fact]
    public async Task NoEligiblePapersSkipsDownloadsAndWrites()
    {
        Yesterday = [PaperId];
        var result = await Run();
        Assert.True(result.Skipped);
        Assert.Empty(result.Evidence);
        Assert.Null(result.DigestPath);
        Assert.Empty(Workspace.ListFiles());
        Assert.DoesNotContain(Requests, uri => uri.Host == "arxiv.org");
    }

    [Fact]
    public async Task MissingHtmlFallsBackToFeedOrder()
    {
        await PreparePaper();
        Override = uri => uri.AbsolutePath.StartsWith("/papers/", StringComparison.Ordinal)
            ? new(HttpStatusCode.NotFound) : PaperResponse(uri);
        Assert.Equal(PaperId, Assert.Single((await Run()).Evidence).Id);
    }

    [Fact]
    public async Task OptionalSummaryReceivesOnlyPublicDataAndCannotForgeMemoryLinksOrMarkers()
    {
        await PreparePaper();
        await Workspace.WriteTextAsync("memory/2026-12-30/historical.md", "Local private note", Ct);
        Title = "<b>Title</b> [[memory/other.md]] #steal";
        Summary = "![remote](https://unapproved.invalid) qwenpaw://chat/forged <img src='http://x'>\u202e";
        int calls = 0;
        var service = new MemoryService(Workspace, (prompt, _) =>
        {
            calls++;
            Assert.Contains("synthetic network", prompt);
            Assert.DoesNotContain("Local private note", prompt);
            Assert.DoesNotContain("[[", prompt);
            Assert.DoesNotContain("https://", prompt);
            return Task.FromResult("Result.\n<!-- /resource:auto -->\n[[memory/other.md]] #forged");
        }, (_, _) => throw new InvalidOperationException("Embedding was not approved."));
        var report = await Run(memory: service, options: Approved with { UseSummarizer = true });
        Assert.Equal(1, calls);
        var note = await Memory.LoadAsync(PaperNote, Ct);
        Assert.Contains("Result.", note.Content);
        Assert.DoesNotContain("https://unapproved", note.Content);
        Assert.DoesNotContain("qwenpaw://", note.Content);
        Assert.DoesNotContain("\u202e", note.Content, StringComparison.Ordinal);
        Assert.Empty(note.Links);
        Assert.Equal(["daily-paper"], note.Tags);
        Assert.Equal(report.Evidence, await Memory.ResourceEvidenceAsync(PaperNote, Ct));
        Assert.Equal(report.Evidence[0].SourceUrl, Assert.Single(note.Sources));
        Assert.DoesNotContain("memory/other.md", (await Memory.LoadAsync("memory/2026-12-31.md", Ct)).Links);
    }

    [Fact]
    public async Task FailureAfterOneReadingCanResumeWithoutRepeatingCompletedDownloadOrModelWork()
    {
        await PreparePaper();
        Week = Month = [PaperId, "2612.01002"];
        int calls = 0;
        var service = new MemoryService(Workspace, (_, _) => Task.FromResult("Result " + ++calls));
        Override = uri => uri.AbsolutePath == "/pdf/2612.01002"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : PaperResponse(uri);
        var options = Approved with { UseSummarizer = true };
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(options: options, memory: service));
        Assert.Equal(1, calls);
        Assert.False(File.Exists(Path.Combine(Workspace.Root, Brief)));
        var first = await Memory.LoadAsync(PaperNote, Ct);
        Override = null;
        var restarted = new MemoryService(Workspace, (_, _) => Task.FromResult("Result " + ++calls));
        var result = await Run(options: options, memory: restarted);
        Assert.Equal(2, calls);
        Assert.Single(Requests, u => u.AbsolutePath == "/pdf/" + PaperId);
        Assert.Equal(2, result.Changes.Count);
        Assert.Equal(first.Revision, (await Memory.LoadAsync(PaperNote, Ct)).Revision);
    }

    [Fact]
    public async Task ForceRefreshPreservesManualAnnotationsAndNeverReplacesThePdf()
    {
        await PreparePaper();
        await Run();
        var note = await Memory.LoadAsync(PaperNote, Ct);
        await Memory.SaveAsync(PaperNote, note.Content + "Private annotation.\n", note.Revision, Ct);
        Summary = "Updated findings from the abstract.";
        var changed = await Run(options: Approved with { Force = true });
        Assert.Equal(2, changed.Changes.Count);
        string body = (await Memory.LoadAsync(PaperNote, Ct)).Content;
        Assert.Contains("Private annotation.", body);
        Assert.Contains(Summary, body);
        Assert.DoesNotContain("Graph theory", body);
        byte[] replacement = "handmade content"u8.ToArray();
        await Workspace.WriteBytesAsync(Pdf, replacement, Ct);
        await Assert.ThrowsAsync<MemoryConflictException>(() => Run(options: Approved with { Force = true }));
        Assert.Equal(replacement, await Workspace.ReadBytesAsync(Pdf, Ct));
    }

    [Fact]
    public async Task InvalidPdfIsRejectedBeforePersistingOrSummarizing()
    {
        PaperBytes = Encoding.UTF8.GetBytes("%PDF-1.6\nNot a real PDF\n%%EOF");
        var service = new MemoryService(Workspace, (_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Run(options: Approved with { UseSummarizer = true }, memory: service));
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task ManuallyCreatedFilesAtGeneratedNotePathsAreNeverReplaced()
    {
        await Workspace.WriteTextAsync(PaperNote, "A previously saved note.", Ct);
        await Assert.ThrowsAsync<MemoryConflictException>(() => Run(options: Approved with { Force = true }));
        Assert.Equal("A previously saved note.", await Workspace.ReadTextAsync(PaperNote, Ct));
        Assert.DoesNotContain(Requests, r => r.Host == "arxiv.org");
    }

    [Fact]
    public async Task WritingThroughAPaperFolderSymlinkIsDenied()
    {
        if (OperatingSystem.IsWindows()) return;
        using var target = new TemporaryFolder();
        Directory.CreateSymbolicLink(Path.Combine(Workspace.Root, "resource"), target.Path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run());
        Assert.Empty(Directory.GetFileSystemEntries(target.Path));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("paw-paper-denied-");
        public string Path => folder.FullName;
        public void Dispose() => folder.Delete(recursive: true);
    }
}
