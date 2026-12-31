using QwenPaw.Core;

namespace QwenPaw.Memory.Tests;

public sealed class SearchTests : MemoryFixture
{
    [Fact]
    public async Task BM25UsesPassagesLineReferencesTagsAndGraphEdges()
    {
        const string main = "memory/2026-12-31/release.md";
        const string other = "digest/wiki/config.md";
        const string topic = "digest/procedure/release.md";
        await Workspace.WriteTextAsync(main,
            "---\nname: Project\ntags: [deploy, system]\n---\n# Project\n## Timeline\n" +
            "Sable release is Monday.\nSee [[digest/wiki/config.md#settings|settings]].\n" +
            "## Follow-up\nReview next sprint.", Ct);
        await Workspace.WriteTextAsync(other, "# Settings\nSable uses local storage. #system", Ct);
        await Workspace.WriteTextAsync(topic, "# Procedure\nSee [[memory/2026-12-31/release]].", Ct);
        await Workspace.WriteMemoryAsync("Sable release is Monday.", Ct);

        var results = await Memory.SearchAsync("Sable release", cancellationToken: Ct);
        var hit = results[0];
        Assert.Equal(main, hit.Path);
        Assert.Equal("Project", hit.Name);
        Assert.Equal(7, hit.StartLine);
        Assert.Equal(8, hit.EndLine);
        Assert.Contains("Timeline", hit.Text);
        Assert.Contains("Sable release is Monday.", hit.Text);
        Assert.DoesNotContain("Follow-up", hit.Text);
        Assert.Equal(1, hit.KeywordRank);
        Assert.Null(hit.SemanticRank);
        Assert.Equal([topic], hit.Inlinks);
        Assert.Equal([other], hit.Outlinks);
        Assert.Contains("system", hit.Tags);
        Assert.DoesNotContain(results, item => item.Path == "MEMORY.md");
        Assert.All(await Memory.SearchAsync("Sable", tags: ["DEPLOY"], cancellationToken: Ct),
            result => Assert.Equal(main, result.Path));
        Assert.Equal(2, (await Memory.TagsAsync(Ct)).Single(t => t.Name == "system").FileCount);
        Assert.Equal([main], await Memory.BacklinksAsync(other, Ct));
        var answer = await Memory.ExecuteAsync(new ToolCall("query", "memory_search",
            """{"query":"Sable release","tags":["deploy"]}"""), Ct);
        Assert.Contains("lines 7", answer.Text);
        Assert.Contains("Linked from", answer.Text);
        Assert.Contains("Links to", answer.Text);
        Assert.False(answer.IsError);
    }

    [Fact]
    public async Task EmbeddingSearchRetrievesSynonymsAndReusesUnchangedPassages()
    {
        int calls = 0;
        var memory = new MemoryService(Workspace, embed: (text, _) =>
        {
            calls++;
            return Task.FromResult(text.Contains("train", StringComparison.OrdinalIgnoreCase) || text == "railway"
                ? new float[] { 1, 0 } : new float[] { 0, 1 });
        });
        await Workspace.WriteTextAsync("memory/a.md", "Catch the train at noon.", Ct);
        await Workspace.WriteTextAsync("memory/b.md", "The harbor is busy.", Ct);
        var result = Assert.Single(await memory.SearchAsync("railway", cancellationToken: Ct));
        Assert.Equal("memory/a.md", result.Path);
        Assert.Equal(1, result.SemanticRank);
        Assert.Null(result.KeywordRank);
        Assert.Equal(3, calls);
        Assert.Single(await memory.SearchAsync("railway", cancellationToken: Ct));
        Assert.Equal(4, calls);
        await Workspace.WriteTextAsync("memory/a.md", "Take a walk at noon.", Ct);
        Assert.Empty(await memory.SearchAsync("railway", cancellationToken: Ct));
        Assert.Equal(6, calls);
        memory.ClearSearchCache();
        Assert.Empty(await memory.SearchAsync("railway", cancellationToken: Ct));
        Assert.Equal(9, calls);
        Assert.True(Assert.Single(memory.Tools, t => t.Name == "memory_search").RequiresApproval);
        Assert.False(Assert.Single(Memory.Tools, t => t.Name == "memory_search").RequiresApproval);
    }

    [Fact]
    public async Task RanksFuseAndEmbeddingFailuresFallBackWithoutLeakingSecrets()
    {
        await Workspace.WriteTextAsync("memory/first.md", "Railway station location.", Ct);
        await Workspace.WriteTextAsync("memory/second.md", "Station platform location.", Ct);
        var both = new MemoryService(Workspace, embed: (_, _) => Task.FromResult(new float[] { 1, 1 }));
        var hit = (await both.SearchAsync("railway", cancellationToken: Ct))[0];
        Assert.Equal("memory/first.md", hit.Path);
        Assert.NotNull(hit.KeywordRank);
        Assert.NotNull(hit.SemanticRank);
        var failing = new MemoryService(Workspace, embed: (_, _) =>
            throw new HttpRequestException("sensitive provider details"));
        var result = Assert.Single(await failing.SearchAsync("railway", cancellationToken: Ct));
        Assert.Equal("memory/first.md", result.Path);
        Assert.NotNull(failing.LastEmbeddingWarning);
        Assert.DoesNotContain("sensitive", failing.LastEmbeddingWarning);
        var invalid = new MemoryService(Workspace, embed: (_, _) => Task.FromResult(new[] { float.NaN, 0f }));
        Assert.Single(await invalid.SearchAsync("railway", cancellationToken: Ct));
        Assert.NotNull(invalid.LastEmbeddingWarning);
    }

    [Fact]
    public async Task ContextIncludesRelevantPassagesOnceAndHonorsCancellation()
    {
        await Workspace.WriteTextAsync("memory/one.md", "# Plans\nOrder a replacement sail.", Ct);
        await Workspace.WriteTextAsync("memory/two.md", "Other unrelated content.", Ct);
        var context = await Memory.BuildContextAsync("sail", Ct);
        Assert.Equal(2, context.Split("replacement sail").Length);
        Assert.DoesNotContain("unrelated", context);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Memory.SearchAsync("sail", cancellationToken: cts.Token));
        Assert.Empty(await Memory.SearchAsync("api_key=never-send", cancellationToken: Ct));
        Assert.True((await Memory.ExecuteAsync(new ToolCall("id", "memory_search", "{}"), Ct)).IsError);
        var clock = await Memory.ExecuteAsync(new ToolCall("clock", "get_current_time", "{}"), Ct);
        Assert.False(clock.IsError);
    }

    [Fact]
    public async Task EditingAndDeletingNotesRefreshesSearchEvenIfTheTimestampIsRestored()
    {
        const string relative = "memory/one.md";
        string full = Path.Combine(Workspace.Root, relative);
        await Workspace.WriteTextAsync(relative, "Cobalt.", Ct);
        var timestamp = File.GetLastWriteTimeUtc(full);
        Assert.Single(await Memory.SearchAsync("cobalt", cancellationToken: Ct));
        await File.WriteAllTextAsync(full, "Quartz.", Ct);
        File.SetLastWriteTimeUtc(full, timestamp);
        Assert.Empty(await Memory.SearchAsync("cobalt", cancellationToken: Ct));
        Assert.Single(await Memory.SearchAsync("quartz", cancellationToken: Ct));
        Workspace.DeleteFile(relative);
        Assert.Empty(await Memory.SearchAsync("quartz", cancellationToken: Ct));
    }
}
