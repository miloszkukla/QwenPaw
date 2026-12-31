using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Creator.Tests;

public sealed partial class CreatorTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("paw-creator-test-");
    private readonly WorkspaceService workspace;
    private readonly CreatorService creator;
    private string StoreRoot => Path.Combine(root.FullName, "private");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static byte[] Pixel => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    public CreatorTests()
    {
        workspace = new WorkspaceService(Path.Combine(root.FullName, "workspace"));
        creator = new CreatorService(StoreRoot, workspace);
    }

    private Task<CreatorProject> CreateAsync() =>
        creator.CreateAsync("Synthetic cut", "An offline test", width: 320, height: 180, cancellationToken: Token);

    private async Task<CreatorProject> WithImageAsync()
    {
        var p = await CreateAsync();
        return await creator.AddAssetAsync(p.Id, "first.png", Pixel, Token);
    }

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public async Task StoreSurvivesRestartWithIndependentProjects()
    {
        var a = await CreateAsync();
        var b = await creator.CreateAsync("Second", "Other goal", CreatorMode.ShortDrama, cancellationToken: Token);
        var changed = await creator.ApplyAsync(a.Id, new CreatorEdit(Script: "New scene\n終"), a.Version, Token);
        var reopened = new CreatorService(StoreRoot, workspace);
        var list = await reopened.ListAsync(Token);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, item => item.Id == a.Id && item.Version == changed.Version);
        Assert.Contains(list, item => item.Id == b.Id && item.Mode == CreatorMode.ShortDrama);
        Assert.Equal("New scene\n終", (await reopened.GetAsync(a.Id, Token)).Script);
        Assert.Equal("", (await reopened.GetAsync(b.Id, Token)).Script);
        Assert.Empty(workspace.ListFiles(recursive: true));
    }

    [Fact]
    public async Task ProposalsHaveBeforeAndAfterAndOnlyReviewPublishes()
    {
        var p = await WithImageAsync();
        var clip = new CreatorClip(p.Assets[0].Id, 1200, Caption: "Start");
        var proposal = await creator.ProposeAsync(p.Id, "First shot", new CreatorEdit("Scene 1", [clip]), p.Version, Token);
        Assert.Equal(p.Version, proposal.Version);
        Assert.Empty(proposal.Timeline);
        Assert.Empty(proposal.Script);
        var draft = Assert.Single(proposal.Proposals);
        var review = await creator.GetReviewAsync(p.Id, draft.Id, Token);
        Assert.Equal(CreatorDecision.Pending, review.Proposal.Status);
        Assert.Empty(review.Before.Timeline);
        Assert.Equal(clip, Assert.Single(review.After.Timeline));
        Assert.Equal("Scene 1", review.After.Script);
        var approved = await creator.ReviewAsync(p.Id, draft.Id, true, Token);
        Assert.Equal(CreatorDecision.Kept, approved.Proposals[0].Status);
        Assert.Equal(approved.Version, approved.Proposals[0].AppliedVersion);
        Assert.Equal(1200, approved.DurationMs);
        Assert.Equal("Scene 1", approved.Script);
        Assert.Equal(p.Version + 1, approved.Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() => creator.ReviewAsync(p.Id, draft.Id, false, Token));
    }

    [Fact]
    public async Task RejectionKeepsContentAndCurrentVersion()
    {
        var p = await CreateAsync();
        var draft = await creator.ProposeAsync(p.Id, "Rewrite", new CreatorEdit("Rejected script"), p.Version, Token);
        var after = await creator.ReviewAsync(p.Id, draft.Proposals[0].Id, false, Token);
        Assert.Equal(p.Version, after.Version);
        Assert.Empty(after.Script);
        Assert.Equal(CreatorDecision.Rejected, Assert.Single(after.Proposals).Status);
        Assert.Single(after.History);
    }

    [Fact]
    public async Task CompetingDraftAndOptimisticEditCannotOverwriteNewWork()
    {
        var p = await CreateAsync();
        var first = await creator.ProposeAsync(p.Id, "A", new CreatorEdit("A"), p.Version, Token);
        var other = await creator.ProposeAsync(p.Id, "B", new CreatorEdit("B"), p.Version, Token);
        var chosen = await creator.ReviewAsync(p.Id, first.Proposals[0].Id, true, Token);
        Assert.Equal("A", chosen.Script);
        Assert.Equal(CreatorDecision.Superseded, chosen.Proposals[1].Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => creator.ReviewAsync(p.Id, other.Proposals[1].Id, true, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            creator.ApplyAsync(p.Id, new CreatorEdit("Stale"), p.Version, Token));
        var stale = await creator.GetReviewAsync(p.Id, other.Proposals[1].Id, Token);
        Assert.Equal("", stale.Before.Script);
        Assert.Equal("B", stale.After.Script);
    }

    [Fact]
    public async Task RollbackPreservesHistoryAndAssetLibrary()
    {
        var p = await WithImageAsync();
        var edit = await creator.ApplyAsync(p.Id, new CreatorEdit("One", [new(p.Assets[0].Id, 1000)]), p.Version, Token);
        var again = await creator.ApplyAsync(p.Id, new CreatorEdit("Two", []), edit.Version, Token);
        var restored = await creator.RollbackAsync(p.Id, edit.Version, Token);
        Assert.Equal("One", restored.Script);
        Assert.Single(restored.Timeline);
        Assert.Equal(again.Version + 1, restored.Version);
        Assert.Equal(edit.Version, restored.History[^1].RestoredFrom);
        Assert.Equal("Two", (await creator.GetRevisionAsync(p.Id, again.Version, Token)).Script);
        var empty = await creator.RollbackAsync(p.Id, 1, Token);
        Assert.Empty(empty.SelectedAssetIds);
        Assert.Empty(empty.Timeline);
        Assert.Single(empty.Assets);
        Assert.Equal(Pixel, await creator.ReadAssetAsync(empty.Id, empty.Assets[0].Id, Token));
    }

    [Fact]
    public async Task WorkspaceImportIsPinnedAndDuplicateImportDoesNotDuplicateTheAsset()
    {
        var p = await CreateAsync();
        await workspace.WriteBytesAsync("uploads/photo.png", Pixel, Token);
        var imported = await creator.ImportAssetAsync(p.Id, "uploads/photo.png", Token);
        var asset = Assert.Single(imported.Assets);
        Assert.Equal("uploads/photo.png", asset.Source);
        var duplicate = await creator.ImportAssetAsync(p.Id, "uploads/photo.png", Token);
        Assert.Equal(imported.Version, duplicate.Version);
        Assert.Single(duplicate.Assets);
        workspace.DeleteFile("uploads/photo.png");
        Assert.Equal(Pixel, await creator.ReadAssetAsync(p.Id, asset.Id, Token));
        var changed = await creator.SelectAsync(p.Id, [], Token);
        Assert.Empty(changed.SelectedAssetIds);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            creator.ProposeAsync(p.Id, "Use hidden media", new CreatorEdit(Timeline: [new(asset.Id, 1500)]), changed.Version, Token));
    }

    [Fact]
    public async Task CancellationPreventsStateChanges()
    {
        var p = await CreateAsync();
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            creator.ApplyAsync(p.Id, new CreatorEdit("Cancelled"), p.Version, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            creator.AddAssetAsync(p.Id, "notes.md", Encoding.UTF8.GetBytes("Test"), stop.Token));
        Assert.Equal(p.Version, (await creator.GetAsync(p.Id, Token)).Version);
    }
}
