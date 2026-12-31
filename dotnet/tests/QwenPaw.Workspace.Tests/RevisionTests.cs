using System.Text;

namespace QwenPaw.Workspace.Tests;

public sealed class RevisionTests : WorkspaceFixture
{
    [Fact]
    public async Task ConditionalSaveHasOneWinnerAcrossServiceInstances()
    {
        Assert.True(await Workspace.WriteIfUnchangedAsync("item.md", "old", null, Ct));
        Assert.False(await Workspace.WriteIfUnchangedAsync("item.md", "wrong", null, Ct));
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            new WorkspaceService(Workspace.Root).WriteIfUnchangedAsync("item.md", $"new {i}", "old", Ct)));
        Assert.Single(results, success => success);
        Assert.StartsWith("new ", await Workspace.ReadTextAsync("item.md", Ct));
    }

    [Fact]
    public async Task RawByteConditionDetectsAPreambleChange()
    {
        await Workspace.WriteTextAsync("item.md", "old", Ct);
        byte[] before = await Workspace.ReadBytesAsync("item.md", Ct);
        await File.WriteAllTextAsync(Local("item.md"), "old", new UTF8Encoding(true), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Workspace.WriteTextIfUnchangedAsync("item.md", "lost", before, Ct));
        Assert.Equal("old", await Workspace.ReadTextAsync("item.md", Ct));
        var current = await Workspace.ReadBytesAsync("item.md", Ct);
        await Workspace.WriteTextIfUnchangedAsync("item.md", "new", current, Ct);
        Assert.Equal("new", await Workspace.ReadTextAsync("item.md", Ct));
        Assert.True((await Workspace.ReadBytesAsync("item.md", Ct)).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Workspace.WriteTextIfUnchangedAsync("deleted.md", "new", current, Ct));
    }
}
