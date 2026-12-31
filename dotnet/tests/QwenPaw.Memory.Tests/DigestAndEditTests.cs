namespace QwenPaw.Memory.Tests;

public sealed class DigestAndEditTests : MemoryFixture
{
    [Fact]
    public async Task DigestRefreshesChangedEvidenceAndRetainsManualContent()
    {
        const string input = "memory/2026-12-31/projects.md";
        const string output = "digest/wiki/2026-12-31.md";
        int calls = 0;
        var service = new MemoryService(Workspace, (prompt, _) =>
        {
            calls++;
            Assert.Contains("Raven", prompt);
            return Task.FromResult("Reconciled version " + calls);
        });
        Assert.Null(await service.ConsolidateAsync(Day, Ct));
        var original = await Memory.SaveAsync(input, "# Project\nWe chose Raven. #database", cancellationToken: Ct);
        var digest = await service.ConsolidateAsync(Day, Ct);
        Assert.NotNull(digest);
        Assert.Equal(output, digest.Path);
        Assert.Equal(original.Content, (await service.LoadAsync(input, Ct)).Content);
        Assert.Contains(input, digest.Links);
        Assert.Contains("database", digest.Tags);
        Assert.Contains(output, await service.BacklinksAsync(input, Ct));
        Assert.DoesNotContain("qwenpaw://", digest.Content);
        Assert.Equal(digest.Revision, (await service.ConsolidateAsync(Day, Ct))?.Revision);
        Assert.Equal(1, calls);
        await service.SaveAsync(output, digest.Content + "Handwritten conclusion.\n", digest.Revision, Ct);
        await service.SaveAsync(input, original.Content + "\nThe schedule changed.", original.Revision, Ct);
        var updated = await service.ConsolidateAsync(Day, Ct);
        Assert.NotNull(updated);
        Assert.Contains("Handwritten conclusion.", updated.Content);
        Assert.DoesNotContain("Reconciled version 1", updated.Content);
        Assert.Contains("Reconciled version 2", updated.Content);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DurableTopicsRetainOlderDaysAndAcceptRelatedWikilinks()
    {
        const string earlier = "memory/2026-12-23/preferences.md";
        const string later = "memory/2026-12-31/preferences.md";
        await Workspace.WriteTextAsync(earlier, "# Editor\nUse a dark theme.", Ct);
        await Workspace.WriteTextAsync(later, "# Editor\nUse the dark high contrast theme.", Ct);
        var first = await Memory.ConsolidateTopicAsync("Editor settings", [earlier], "personal", Ct);
        var second = await Memory.ConsolidateTopicAsync("Editor settings", [later], "personal", Ct);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.Path, second.Path);
        Assert.Equal("digest/personal/editor-settings.md", second.Path);
        Assert.Contains(earlier, second.Links);
        Assert.Contains(later, second.Links);
        Assert.Contains("high contrast", second.Content);
        Assert.Contains("dark theme", second.Content);
        await Assert.ThrowsAsync<ArgumentException>(() => Memory.ConsolidateTopicAsync("bad", [earlier], "..", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Memory.ConsolidateTopicAsync("other", [first.Path], "wiki", Ct));
    }

    [Fact]
    public async Task ModelCannotCommitAfterAnInputChanged()
    {
        const string source = "memory/2026-12-31/change.md";
        await Workspace.WriteTextAsync(source, "Initial evidence.", Ct);
        var service = new MemoryService(Workspace, async (_, token) =>
        {
            await Workspace.WriteTextAsync(source, "Different evidence.", token);
            return "Stale result.";
        });
        await Assert.ThrowsAsync<MemoryConflictException>(() => service.ConsolidateAsync(Day, Ct));
        Assert.False(File.Exists(Path.Combine(Workspace.Root, "digest/wiki/2026-12-31.md")));
    }

    [Fact]
    public async Task OptimisticEditsRequireTheExactRevisionAndProtectUserChanges()
    {
        var original = await Memory.SaveAsync("MEMORY.md", "Remember this.", cancellationToken: Ct);
        await Assert.ThrowsAsync<MemoryConflictException>(() =>
            Memory.SaveAsync("MEMORY.md", "Unauthorized overwrite", cancellationToken: Ct));
        var changed = await Memory.SaveAsync("MEMORY.md", "Updated memory.", original.Revision, Ct);
        Assert.NotEqual(original.Revision, changed.Revision);
        await Assert.ThrowsAsync<MemoryConflictException>(() =>
            Memory.SaveAsync("MEMORY.md", "Stale", original.Revision, Ct));
        Assert.Equal("Updated memory.", await Workspace.ReadMemoryAsync(Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Memory.SaveAsync("MEMORY.md", "password=unsafe-value", changed.Revision, Ct));
        Assert.Equal("Updated memory.", await Workspace.ReadMemoryAsync(Ct));
    }

    [Theory]
    [InlineData("../memory/escape.md")]
    [InlineData("memory/../credentials.md")]
    [InlineData(@"digest\..\notes.md")]
    [InlineData("memory/.hidden.md")]
    [InlineData("MEMORY.md/other.md")]
    [InlineData("SOUL.md")]
    [InlineData("digest/wiki/data.json")]
    [InlineData("/tmp/memory/name.md")]
    public async Task EditorIsLimitedToMemoryMarkdown(string path)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Memory.SaveAsync(path, "test", cancellationToken: Ct));
        Assert.Empty(Workspace.ListFiles());
    }
}
