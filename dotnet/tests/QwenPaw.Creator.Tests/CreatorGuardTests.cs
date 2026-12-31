namespace QwenPaw.Creator.Tests;

public sealed partial class CreatorTests
{
    [Theory]
    [InlineData("../bad")]
    [InlineData("projects/id")]
    [InlineData(".")]
    [InlineData("/tmp")]
    [InlineData("")]
    [InlineData("1234567890123456789012345678901Z")]
    public async Task ProjectIdentifiersCannotSelectArbitraryPaths(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => creator.GetAsync(id, Token));
    }

    [Theory]
    [InlineData("a.png")]
    [InlineData("a.mp4")]
    [InlineData("a.webm")]
    [InlineData("a.vbs")]
    [InlineData("a.m3u8")]
    [InlineData("a.svg")]
    [InlineData("../private.md")]
    [InlineData("folder/file.md")]
    [InlineData(@"C:\file.md")]
    [InlineData(".hidden.md")]
    [InlineData("x\r\nname.md")]
    public async Task RejectsUnsafeNamesAndDisguisedMedia(string name)
    {
        var p = await CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => creator.AddAssetAsync(p.Id, name, "text"u8.ToArray(), Token));
        Assert.Empty((await creator.GetAsync(p.Id, Token)).Assets);
    }

    [Theory]
    [InlineData("../private/project.md")]
    [InlineData(".env")]
    [InlineData("config.json")]
    [InlineData("secrets/private.md")]
    [InlineData("/tmp/source.png")]
    public async Task SourceImportRespectsWorkspaceGuards(string path)
    {
        var p = await CreateAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => creator.ImportAssetAsync(p.Id, path, Token));
    }

    [Fact]
    public void StorageCannotOverlapWorkspaceOrChooseARelativeBinary()
    {
        Assert.Throws<ArgumentException>(() => new CreatorService(workspace.Root, workspace));
        Assert.Throws<ArgumentException>(() => new CreatorService(Path.Combine(workspace.Root, "creator"), workspace));
        Assert.Throws<ArgumentException>(() => new CreatorService(root.FullName, workspace));
        Assert.Throws<ArgumentException>(() => new CreatorService(StoreRoot, workspace, "ffmpeg"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(99, 0)]
    [InlineData(600001, 0)]
    [InlineData(1500, -1)]
    [InlineData(1500, 5)]
    public async Task InvalidShotDurationOrImageOffsetCannotBePublished(int duration, int start)
    {
        var p = await WithImageAsync();
        var edit = new CreatorEdit(Timeline: [new(p.Assets[0].Id, duration, start)]);
        await Assert.ThrowsAsync<ArgumentException>(() => creator.ProposeAsync(p.Id, "Invalid shot", edit, p.Version, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => creator.ApplyAsync(p.Id, edit, p.Version, Token));
        Assert.Empty((await creator.GetAsync(p.Id, Token)).Timeline);
    }

    [Fact]
    public async Task SelectionAndTimelineCannotCrossProjectBoundaries()
    {
        var first = await WithImageAsync();
        var second = await WithImageAsync();
        string id = first.Assets[0].Id;
        await Assert.ThrowsAsync<ArgumentException>(() => creator.SelectAsync(second.Id, [id], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => creator.SelectAsync(first.Id, [id, id], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => creator.ReadAssetAsync(second.Id, id, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            creator.ApplyAsync(second.Id, new CreatorEdit(Timeline: [new(id, 500)]), second.Version, Token));
    }

    [Fact]
    public async Task TamperedSourcesAndOldRevisionsFailClosed()
    {
        var p = await WithImageAsync();
        var asset = Assert.Single(p.Assets);
        string folder = Path.Combine(StoreRoot, "projects", p.Id);
        await File.WriteAllBytesAsync(Path.Combine(folder, "media", asset.Id + ".bin"), [1, 2, 3], Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => creator.ReadAssetAsync(p.Id, asset.Id, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => creator.ExportAsync(p.Id, cancellationToken: Token));
        var revision = p.History[0];
        await File.WriteAllTextAsync(Path.Combine(folder, "revisions", revision.Digest + ".json"), "{}", Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => creator.RollbackAsync(p.Id, revision.Version, Token));
        Assert.Equal(p.Version, (await creator.GetAsync(p.Id, Token)).Version);
    }

    [Fact]
    public async Task ConcurrentWritersCannotPublishDifferentEditsOnTheSameVersion()
    {
        var p = await CreateAsync();
        var other = new CreatorService(StoreRoot, workspace);
        async Task<bool> Attempt(CreatorService service, string script)
        {
            try
            {
                await service.ApplyAsync(p.Id, new CreatorEdit(script), p.Version, Token);
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }
        var successes = await Task.WhenAll(Attempt(creator, "a"), Attempt(other, "b"));
        Assert.Single(successes, ok => ok);
        var current = await creator.GetAsync(p.Id, Token);
        Assert.Equal(p.Version + 1, current.Version);
        Assert.Contains(current.Script, new[] { "a", "b" });
    }
}
