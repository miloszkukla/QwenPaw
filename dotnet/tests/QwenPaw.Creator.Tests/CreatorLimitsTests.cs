namespace QwenPaw.Creator.Tests;

public sealed partial class CreatorTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(641, 360)]
    [InlineData(640, 359)]
    [InlineData(128, 4096)]
    [InlineData(3840, 3840)]
    public async Task RejectsInvalidOutputGeometry(int width, int height)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            creator.CreateAsync("Test", "Test", width: width, height: height, cancellationToken: Token));
    }

    [Fact]
    public async Task RefusesSensitiveFilePickerDataBeforePublishing()
    {
        var p = await CreateAsync();
        byte[] content = "-----BEGIN PRIVATE KEY-----\nsynthetic\n-----END PRIVATE KEY-----"u8.ToArray();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            creator.AddAssetAsync(p.Id, "reference.md", content, Token));
        var after = await creator.GetAsync(p.Id, Token);
        Assert.Empty(after.Assets);
        Assert.Equal(p.Version, after.Version);
        Assert.Empty(Directory.GetFiles(Path.Combine(StoreRoot, "projects", p.Id, "media")));
    }

    [Fact]
    public async Task RefusesBlankOrUnchangedChangesAndOversizedTimelines()
    {
        var p = await WithImageAsync();
        var id = p.Assets[0].Id;
        await Assert.ThrowsAsync<ArgumentException>(() => creator.ApplyAsync(p.Id, new CreatorEdit(), p.Version, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            creator.ProposeAsync(p.Id, "", new CreatorEdit("Draft"), p.Version, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            creator.ApplyAsync(p.Id, new CreatorEdit(Timeline: Enumerable.Repeat(new CreatorClip(id, 500), 121).ToArray()),
                p.Version, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            creator.ApplyAsync(p.Id, new CreatorEdit(Timeline: Enumerable.Repeat(new CreatorClip(id, 600_000), 7).ToArray()),
                p.Version, Token));
        Assert.Equal(p.Version, (await creator.GetAsync(p.Id, Token)).Version);
    }

    [Fact(Skip = "A trusted local FFmpeg and FFprobe installation is required.", SkipUnless = nameof(HasMediaTools))]
    public async Task CancelledRenderLeavesThePublishedProjectIntact()
    {
        var p = await creator.CreateAsync("Cancel", "Offline", cancellationToken: Token);
        var image = await creator.AddAssetAsync(p.Id, "test.png", Pixel, Token);
        var cut = await creator.ApplyAsync(p.Id, new CreatorEdit(Timeline: [new(image.Assets[0].Id, 120_000)]),
            image.Version, Token);
        var editor = new CreatorService(StoreRoot, workspace, "/usr/bin/ffmpeg");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var render = editor.ExportAsync(p.Id, CreatorExportFormat.Video, cancel.Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => render.WaitAsync(TimeSpan.FromSeconds(8), Token));
        Assert.Equal(cut.Version, (await creator.GetAsync(p.Id, Token)).Version);
    }
}
