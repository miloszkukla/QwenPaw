namespace QwenPaw.Coding.Tests;

public sealed partial class TurnProjectTests : CodingFixture
{
    private readonly string profile;
    private readonly string agent;
    private readonly string other;
    private readonly ProjectSelection selection;

    public TurnProjectTests()
    {
        profile = Directory.CreateDirectory(Local("profile")).FullName;
        agent = Directory.CreateDirectory(Path.Combine(profile, "workspaces", "agent")).FullName;
        other = Directory.CreateDirectory(Path.Combine(profile, "workspaces", "other")).FullName;
        selection = new ProjectSelection(agent);
    }

    private GitProject Turn(string? root = null, Func<string, bool>? protectedPath = null, Func<bool>? selected = null) =>
        selection.OpenForTurn(root ?? Root, profile, protectedPath ?? (_ => false), selected ?? (() => true));

    [Fact]
    public async Task OrdinarySourcesSupportRealFileOperationsWithoutGitSettingsOrAgentChanges()
    {
        Write("src/Program.cs", "first\r\nsecond\r\n");
        Write(".github/workflows/build.yml", "name: build");
        Write("appsettings.json", "{}");
        Write("memory/algorithm.cs", "class Page {}");
        var editor = Turn(Root + Path.DirectorySeparatorChar);
        Assert.Equal(Root, editor.Root);
        Assert.Equal([".github", "memory", "src", "appsettings.json"],
            (await editor.BrowseAsync("", Ct)).Entries.Select(e => e.Name));
        var file = await editor.OpenTextAsync("src/Program.cs", Ct);
        Assert.Equal("first\nsecond\n", file.Text);
        var saved = await editor.SaveTextAsync(file, "first\nchanged\n", Ct);
        Assert.Equal("first\nchanged\n", saved.Text);
        Assert.Equal("first\r\nchanged\r\n", File.ReadAllText(FileAt("src/Program.cs")));
        var created = await editor.CreateTextAsync("src/新.cs", "class 新 {}", Ct);
        Assert.Equal("class 新 {}", (await editor.OpenTextAsync(created.Path, Ct)).Text);
        await Assert.ThrowsAnyAsync<IOException>(() => editor.CreateTextAsync(created.Path, "unreviewed", Ct));
        Assert.False(Directory.Exists(FileAt(".git")));
        Assert.False(Directory.Exists(FileAt(".qwenpaw")));
        Assert.Empty(Directory.GetFileSystemEntries(agent));
        Assert.False(selection.Get().Enabled);
        Assert.Equal(agent, selection.Get().Primary.Path);
    }

    [Fact]
    public async Task FactoryDoesNotReadOrOverwriteEvenCorruptSavedSelections()
    {
        selection.SetEnabled(true);
        selection.Select(Workspace, "Default");
        selection.Select(Workspace, "Session", "chat");
        var path = Path.Combine(agent, ".qwenpaw", "projects.json");
        var before = File.ReadAllBytes(path);
        await Turn().CreateTextAsync("new.md", "one", Ct);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.True(selection.Get().Enabled);
        Assert.Equal(Workspace, selection.Get().Primary.Path);
        Assert.Equal("Session", selection.Get("chat").Primary.Label);
        File.WriteAllText(path, "{invalid");
        var project = Turn();
        Assert.Equal("one", (await project.OpenTextAsync("new.md", Ct)).Text);
        Assert.Equal("{invalid", File.ReadAllText(path));
        Assert.Throws<InvalidDataException>(() => selection.Get());
    }

    [Fact]
    public async Task OnlyTheOpeningTurnCanPublishItsSnapshotAndConflictChecksArePreserved()
    {
        Write("note.md", "old");
        var first = Turn();
        var second = Turn();
        var saved = await first.OpenTextAsync("note.md", Ct);
        var normal = await Project.OpenTextAsync("note.md", Ct);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => second.SaveTextAsync(saved, "other turn", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(saved, "normal", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => first.SaveTextAsync(normal, "wrong origin", Ct));
        var stamp = File.GetLastWriteTimeUtc(FileAt("note.md"));
        Write("note.md", "new");
        File.SetLastWriteTimeUtc(FileAt("note.md"), stamp);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => first.SaveTextAsync(saved, "replace", Ct));
        Assert.Equal("new", File.ReadAllText(FileAt("note.md")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task CustomRulesCoverProjectRelativePathsAndParentsAndAreRecheckedOnSave()
    {
        Write("public.md", "public");
        Write("src/blocked.cs", "protected");
        Write("src/visible.cs", "visible");
        Write("private/note.md", "private");
        var denied = new HashSet<string>(StringComparer.Ordinal) { "private", "src/blocked.cs" };
        var editor = Turn(protectedPath: denied.Contains);
        Assert.Equal(["src", "public.md"], (await editor.BrowseAsync("", Ct)).Entries.Select(e => e.Path));
        Assert.Equal("src/visible.cs", Assert.Single((await editor.BrowseAsync("src", Ct)).Entries).Path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync("src/blocked.cs", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync("private/note.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.CreateTextAsync("private/new.md", "no", Ct));
        var original = await editor.OpenTextAsync("src/visible.cs", Ct);
        denied.Add("src");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.SaveTextAsync(original, "no", Ct));
        Assert.Equal("visible", File.ReadAllText(FileAt(original.Path)));
    }

    [Theory]
    [InlineData("browse")]
    [InlineData("read")]
    [InlineData("create")]
    [InlineData("save")]
    public async Task EveryEditorOperationRechecksTheLiveGrantAndARevokedTurnStaysClosed(string action)
    {
        Write("note.md", "original");
        bool enabled = true;
        var editor = Turn(selected: () => enabled);
        var snapshot = await editor.OpenTextAsync("note.md", Ct);
        enabled = false;
        Task Attempt() => action switch
        {
            "browse" => editor.BrowseAsync("", Ct),
            "read" => editor.OpenTextAsync("note.md", Ct),
            "create" => editor.CreateTextAsync("new.md", "bad", Ct),
            _ => editor.SaveTextAsync(snapshot, "bad", Ct)
        };
        await Assert.ThrowsAsync<ProjectFileConflictException>(Attempt);
        enabled = true;
        await Assert.ThrowsAsync<ProjectFileConflictException>(Attempt);
        Assert.Equal("original", File.ReadAllText(FileAt("note.md")));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LosingSelectionAfterTemporaryFlushDiscardsTheDraftBeforePublication(bool create)
    {
        Write("note.md", "original");
        bool selected = true;
        var editor = Turn(protectedPath: _ =>
        {
            if (Directory.EnumerateFiles(Root, ".qwenpaw-edit-*.tmp").Any()) selected = false;
            return false;
        }, selected: () => selected);
        var original = await editor.OpenTextAsync("note.md", Ct);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => create
            ? editor.CreateTextAsync("new.md", "discard", Ct)
            : editor.SaveTextAsync(original, "discard", Ct));
        Assert.False(selected);
        Assert.Equal("original", File.ReadAllText(FileAt("note.md")));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LosingSelectionDuringAReadDoesNotReturnTheResult(bool browse)
    {
        Write("note.md", "original");
        bool selected = true;
        var editor = Turn(protectedPath: _ => selected = false, selected: () => selected);
        if (browse)
            await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.BrowseAsync("", Ct));
        else
            await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.OpenTextAsync("note.md", Ct));
    }

    [Fact]
    public async Task TurnHandlesCannotRunGitCommandsButOrdinaryEditorsRemainUsable()
    {
        var turn = Turn();
        Func<Task>[] operations =
        [
            () => turn.InitializeAsync(Ct), () => turn.StatusAsync(Ct), () => turn.BranchesAsync(Ct),
            () => turn.HistoryAsync(1, Ct), () => turn.DiffAsync(cancellationToken: Ct),
            () => turn.CommitDiffAsync("0123456", Ct), () => turn.CheckoutAsync("main", false, Ct),
            () => turn.StageAllAsync(Ct), () => turn.UnstageAllAsync(Ct), () => turn.StageAsync(["file.md"], Ct),
            () => turn.UnstageAsync(["file.md"], Ct), () => turn.CommitAsync("not permitted", Ct),
            () => turn.ForkAsync("review", Ct), () => turn.ListForksAsync(Ct)
        ];
        foreach (var operation in operations)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(operation);
        Assert.Empty(Directory.GetFileSystemEntries(Root));
        Assert.False((await Project.StatusAsync(Ct)).IsRepository);
    }
}
