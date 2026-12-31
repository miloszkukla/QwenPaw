namespace QwenPaw.Coding.Tests;

public sealed class ForkTests : CodingFixture
{
    [Fact]
    public async Task WorktreeStartsAtCommittedHeadAndLeavesParentChangesAlone()
    {
        var first = await InitialCommitAsync();
        Write("notes.md", "Local edit.\n");
        Write("secret-local.md", "Private note.\n");
        Write(".worktreeinclude", "secret-local.md\n");
        var fork = await Project.ForkAsync("review_5", Ct);
        Assert.Equal(FileAt(Path.Combine(".qwenpaw", "worktrees", "review_5")), fork.Path);
        Assert.Equal(first.Hash, fork.Head);
        Assert.Equal("fork/review_5", fork.Branch);
        Assert.Equal(fork, Assert.Single(await new GitProject(Root).ListForksAsync(Ct)));
        Assert.Equal("First line.\n", File.ReadAllText(Path.Combine(fork.Path, "notes.md")));
        Assert.False(File.Exists(Path.Combine(fork.Path, "secret-local.md")));

        var selected = new ProjectSelection(Workspace);
        selected.SetProjects([new(Root), new(Workspace, "Notes")]);
        var snapshot = selected.Get("chat", fork);
        Assert.Equal("fork", snapshot.Source);
        Assert.Equal(fork.Path, snapshot.Primary.Path);
        Assert.Equal(Workspace, snapshot.Projects[1].Path);
        var child = selected.Open("chat", fork);
        Assert.Equal(fork.Branch, (await child.StatusAsync(Ct)).Branch);
        File.WriteAllText(Path.Combine(fork.Path, "notes.md"), "Fork edit.\n");
        await child.StageAllAsync(Ct);
        var second = await child.CommitAsync("Isolated edit", Ct);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.Equal(second.Hash, Assert.Single(await Project.ListForksAsync(Ct)).Head);

        var parent = await Project.StatusAsync(Ct);
        Assert.Equal("main", parent.Branch);
        Assert.Equal(first.Hash, parent.Head);
        Assert.Equal("Local edit.\n", File.ReadAllText(FileAt("notes.md")));
        Assert.DoesNotContain(parent.Changes, x => x.Path.StartsWith(".qwenpaw/"));
        Assert.Equal(Root, selected.Get("chat").Primary.Path);
        await Assert.ThrowsAsync<IOException>(() => Project.ForkAsync("review_5", Ct));
        Assert.Equal("Fork edit.\n", File.ReadAllText(Path.Combine(fork.Path, "notes.md")));
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("/tmp/other")]
    [InlineData("two/levels")]
    [InlineData("--force")]
    [InlineData("id\\another")]
    [InlineData("")]
    [InlineData(".git")]
    public async Task ForkRejectsUnsafeIdentifiersBeforeCreatingAnything(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Project.ForkAsync(id, Ct));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public async Task ForkRequiresRepositoryWithACommit()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.ForkAsync(cancellationToken: Ct));
        await Project.InitializeAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.ForkAsync(cancellationToken: Ct));
        Assert.False(Directory.Exists(FileAt(".qwenpaw")));
    }

    [Fact]
    public async Task RejectsForkOutsideTheSelectedRepository()
    {
        await InitialCommitAsync();
        var selection = new ProjectSelection(Workspace);
        selection.Select(Root);
        var invalid = new ProjectFork(Workspace, "fork/approval", "bad");
        Assert.Throws<UnauthorizedAccessException>(() => selection.Get(fork: invalid));
        Assert.Throws<UnauthorizedAccessException>(() => selection.Get(fork: invalid with { Path = Root }));
    }

    [Fact]
    public async Task RejectsLinkedWorktreeParentsAndForgedGitfiles()
    {
        if (OperatingSystem.IsWindows())
            return;
        await InitialCommitAsync();
        Directory.CreateSymbolicLink(FileAt(".qwenpaw"), Workspace);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.ForkAsync("review", Ct));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));
        File.WriteAllText(Path.Combine(Workspace, ".git"), $"gitdir: {FileAt(".git")}\n");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new GitProject(Workspace).StatusAsync(Ct));
    }
}
