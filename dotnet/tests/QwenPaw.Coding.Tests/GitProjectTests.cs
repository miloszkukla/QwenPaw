namespace QwenPaw.Coding.Tests;

public sealed class GitProjectTests : CodingFixture
{
    [Fact]
    public async Task OpeningAProjectNeverInitializesOrInheritsAnotherRepository()
    {
        Write("notes.md", "draft");
        Assert.False((await Project.StatusAsync(Ct)).IsRepository);
        Assert.False(Directory.Exists(FileAt(".git")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.StageAllAsync(Ct));

        await Project.InitializeAsync(Ct);
        var status = await Project.StatusAsync(Ct);
        Assert.True(status.IsRepository);
        Assert.Equal("main", status.Branch);
        Assert.Empty(status.Head);
        Assert.Equal(new ChangedFile("notes.md", "?", false), Assert.Single(status.Changes));
        Assert.Empty(await Project.HistoryAsync(cancellationToken: Ct));
        var nested = new GitProject(Directory.CreateDirectory(FileAt("subproject")).FullName);
        Assert.False((await nested.StatusAsync(Ct)).IsRepository);
        await Assert.ThrowsAsync<InvalidOperationException>(() => nested.CommitAsync("Wrong repository", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.InitializeAsync(Ct));
    }

    [Fact]
    public async Task UntrackedAndUnbornChangesCanBePreviewedStagedAndUnstaged()
    {
        await Project.InitializeAsync(Ct);
        const string name = "文档/first file.md";
        Write(name, "A new line.\n");
        string diff = await Project.DiffAsync(name, untracked: true, cancellationToken: Ct);
        Assert.Contains("+A new line.", diff);
        await Project.StageAsync([name], Ct);
        Assert.Equal(new ChangedFile(name, "A", true), Assert.Single((await Project.StatusAsync(Ct)).Changes));
        Assert.Contains("+A new line.", await Project.DiffAsync(name, staged: true, cancellationToken: Ct));
        await Project.UnstageAsync([name], Ct);
        Assert.Equal(new ChangedFile(name, "?", false), Assert.Single((await Project.StatusAsync(Ct)).Changes));
        Assert.Equal("A new line.\n", File.ReadAllText(FileAt(name)));
    }

    [Fact]
    public async Task CommitUsesOnlyTheIndexAndLeavesNewerChangesInPlace()
    {
        var first = await InitialCommitAsync();
        Assert.Equal("QwenPaw", first.Author);
        Assert.Equal("Initial notes", first.Message);
        Assert.Contains("+First line.", await Project.CommitDiffAsync(first.Hash, Ct));
        Write("notes.md", "Staged.\n");
        await Project.StageAsync(["notes.md"], Ct);
        Write("notes.md", "Unstaged.\n");
        var status = await Project.StatusAsync(Ct);
        Assert.Equal([new ChangedFile("notes.md", "M", true), new ChangedFile("notes.md", "M", false)], status.Changes);
        Assert.Contains("+Staged.", await Project.DiffAsync("notes.md", true, cancellationToken: Ct));
        Assert.Contains("+Unstaged.", await Project.DiffAsync("notes.md", cancellationToken: Ct));

        var next = await Project.CommitAsync("A | subject\n\nBody with ✓ and $HOME.", Ct);
        Assert.Equal("A | subject", next.Message);
        Assert.NotEqual(first.Hash, next.Hash);
        var history = await Project.HistoryAsync(cancellationToken: Ct);
        Assert.Equal([next, first], history);
        Assert.Equal(next, Assert.Single(await Project.HistoryAsync(1, Ct)));
        Assert.Contains("+Staged.", await Project.CommitDiffAsync(next.Hash[..12], Ct));
        Assert.DoesNotContain("Unstaged.", await Project.CommitDiffAsync(next.Hash, Ct));
        Assert.False(Assert.Single((await Project.StatusAsync(Ct)).Changes).Staged);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.CommitAsync("No staged changes", Ct));
    }

    [Fact]
    public async Task ExposesDotfilesAndStagesOnlyLiteralNames()
    {
        await Project.InitializeAsync(Ct);
        string[] names = ["-n", "file[1].md", "file1.md", ".gitignore", "subfolder/有 空格.md"];
        foreach (string name in names)
            Write(name, name == ".gitignore" ? "ignored.log\n" : "value");
        Write("ignored.log", "ignored");
        Write(".qwenpaw/projects.json", "{}");
        await Project.StageAsync(["file[1].md", "-n"], Ct);
        var partial = await Project.StatusAsync(Ct);
        Assert.Equal(names.Length, partial.Changes.Count);
        Assert.Equal(["-n", "file[1].md"], partial.Changes.Where(x => x.Staged).Select(x => x.Path));
        await Project.StageAllAsync(Ct);
        Assert.All((await Project.StatusAsync(Ct)).Changes, x => Assert.True(x.Staged));
        await Project.UnstageAllAsync(Ct);
        Assert.All((await Project.StatusAsync(Ct)).Changes, x => Assert.False(x.Staged));
    }

    [Fact]
    public async Task RenameAndDeletePreserveBothPathsWhenUnstaging()
    {
        await InitialCommitAsync();
        File.Move(FileAt("notes.md"), FileAt("new -> name.md"));
        await Project.StageAllAsync(Ct);
        var changed = Assert.Single((await Project.StatusAsync(Ct)).Changes);
        Assert.Equal(new ChangedFile("new -> name.md", "R", true, "notes.md"), changed);
        await Project.UnstageAsync([changed.Path], Ct);
        var unstaged = (await Project.StatusAsync(Ct)).Changes;
        Assert.Contains(new ChangedFile("notes.md", "D", false), unstaged);
        Assert.Contains(new ChangedFile(changed.Path, "?", false), unstaged);
    }

    [Fact]
    public async Task BranchesAndTrackingCountsReadOnlyLocalReferences()
    {
        await InitialCommitAsync();
        await GitAsync("config", "remote.team.url", "https://example.invalid/no-network");
        await GitAsync("config", "remote.team.fetch", "+refs/heads/*:refs/remotes/team/*");
        await GitAsync("update-ref", "refs/remotes/team/main", "HEAD");
        await GitAsync("branch", "--set-upstream-to=team/main", "main");
        await Project.CheckoutAsync("feature/note", create: true, cancellationToken: Ct);
        var branches = await Project.BranchesAsync(Ct);
        Assert.Contains(new BranchInfo("main", false, false), branches);
        Assert.Contains(new BranchInfo("feature/note", true, false), branches);
        Assert.Contains(new BranchInfo("team/main", false, true), branches);
        await Project.CheckoutAsync("main", cancellationToken: Ct);
        Write("notes.md", "Ahead.");
        await Project.StageAllAsync(Ct);
        var next = await Project.CommitAsync("Ahead of local tracking ref", Ct);
        var status = await Project.StatusAsync(Ct);
        Assert.Equal(1, status.Ahead);
        Assert.Equal(0, status.Behind);
        Assert.Equal("team/main", status.Upstream);
        await GitAsync("switch", "--detach", next.Hash);
        Assert.True((await Project.StatusAsync(Ct)).IsDetached);
    }
}
