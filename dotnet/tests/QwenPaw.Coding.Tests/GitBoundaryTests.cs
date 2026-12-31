namespace QwenPaw.Coding.Tests;

public sealed class GitBoundaryTests : CodingFixture
{
    [Theory]
    [InlineData("../workspace/outside")]
    [InlineData("docs/../../file")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/absolute")]
    [InlineData(":(glob)*")]
    [InlineData(".git/config")]
    [InlineData(".qwenpaw/projects.json")]
    [InlineData(".")]
    [InlineData("sub\\file")]
    public async Task DeniesUnsafeFileArgumentsWithoutChangingTheIndex(string path)
    {
        await Project.InitializeAsync(Ct);
        Write("notes.md", "Keep unstaged.");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.StageAsync([path], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.DiffAsync(path, cancellationToken: Ct));
        Assert.False(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
    }

    [Fact]
    public async Task EmptyOrStaleSelectionNeverMeansAll()
    {
        await Project.InitializeAsync(Ct);
        Write("new.md", "Pending");
        await Assert.ThrowsAsync<ArgumentException>(() => Project.StageAsync([], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Project.UnstageAsync([], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.StageAsync(["new.md", "missing.md"], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Project.CommitAsync("  ", Ct));
        Assert.False(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
    }

    [Fact]
    public async Task BranchAndCommitArgumentsCannotBecomeGitOptions()
    {
        await InitialCommitAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Project.CheckoutAsync("--force", cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Project.CheckoutAsync("@{-1}", cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Project.CommitDiffAsync("--all", Ct));
        await Assert.ThrowsAsync<GitException>(() => Project.CheckoutAsync("feature/../bad", true, Ct));
        await Assert.ThrowsAsync<GitException>(() => Project.CheckoutAsync("missing", cancellationToken: Ct));
        Assert.Equal("main", (await Project.StatusAsync(Ct)).Branch);
    }

    [Fact]
    public async Task RejectsLinkedFilesAndLinkedAncestorReplacement()
    {
        if (OperatingSystem.IsWindows())
            return;
        await Project.InitializeAsync(Ct);
        string outside = Path.Combine(Workspace, "private.md");
        File.WriteAllText(outside, "Protected data");
        File.CreateSymbolicLink(FileAt("link.md"), outside);
        Directory.CreateSymbolicLink(FileAt("external"), Workspace);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.StageAsync(["link.md"], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.DiffAsync("external/private.md",
            untracked: true, cancellationToken: Ct));

        Directory.Move(Root, Local("moved"));
        Directory.CreateSymbolicLink(Root, Workspace);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.StatusAsync(Ct));
        Assert.Equal("Protected data", File.ReadAllText(outside));
    }

    [Fact]
    public async Task RefusesLocalFilterCommandsAndHookPolicies()
    {
        await Project.InitializeAsync(Ct);
        Write("doc.md", "Data");
        await GitAsync("config", "filter.custom.clean", "example-filter");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.StatusAsync(Ct));
        await GitAsync("config", "--unset", "filter.custom.clean");
        await GitAsync("config", "core.hooksPath", "custom-hooks");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.StageAllAsync(Ct));
        Assert.False(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
    }

    [Fact]
    public async Task DoesNotBypassARepositorySigningRequirement()
    {
        await Project.InitializeAsync(Ct);
        Write("new.md", "Pending");
        await Project.StageAllAsync(Ct);
        await GitAsync("config", "commit.gpgsign", "true");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.CommitAsync("Must be signed", Ct));
        Assert.Empty(await Project.HistoryAsync(cancellationToken: Ct));
        Assert.True(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
    }

    [Fact]
    public async Task RejectsRepositoriesThatRedirectTheWorktree()
    {
        await Project.InitializeAsync(Ct);
        await GitAsync("config", "core.worktree", Workspace);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.StatusAsync(Ct));
    }

    [Fact]
    public async Task CancelledOperationsNeverInitializeOrMutate()
    {
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Project.InitializeAsync(cancelled));
        Assert.False(Directory.Exists(FileAt(".git")));
        await Project.InitializeAsync(Ct);
        Write("untracked.md", "Pending");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Project.StageAllAsync(cancelled));
        Assert.False(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
    }
}
