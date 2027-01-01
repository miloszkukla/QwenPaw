using System.Runtime.InteropServices;

namespace QwenPaw.Coding.Tests;

public sealed class EditorBoundaryTests : CodingFixture
{
    [Theory]
    [InlineData("../out.md")]
    [InlineData("docs/../../out.md")]
    [InlineData("docs/./out.md")]
    [InlineData("/tmp/out.md")]
    [InlineData("C:/tmp/out.md")]
    [InlineData("other\\file.md")]
    [InlineData("docs//file.md")]
    [InlineData("name.txt:alternate")]
    [InlineData("file?.md")]
    [InlineData("NUL")]
    [InlineData("COM1.md")]
    [InlineData("name.")]
    [InlineData(".git/config")]
    [InlineData("nested/.Git/HEAD")]
    [InlineData(".qwenpaw/projects.json")]
    [InlineData("nested/.QWENPAW/worktrees/one/file.md")]
    [InlineData("data/.env.local")]
    [InlineData(".npmrc")]
    [InlineData(".npmrc.bak")]
    [InlineData("auth.json.bak.old")]
    [InlineData(".ssh/config")]
    [InlineData("src/private.key")]
    [InlineData("credentials.json")]
    [InlineData("id_rsa")]
    [InlineData("nested/key.pem")]
    [InlineData("name\n.md")]
    [InlineData("name\u202e.md")]
    public async Task PrivateAndNonliteralPathsAreNeverReadOrWritten(string path)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync(path, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.CreateTextAsync(path, "example", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.BrowseAsync(path, Ct));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public async Task InvalidSurrogatesCannotAliasUtf8NamesAndLengthsAreBounded()
    {
        Write("bad\uFFFD.md", "visible");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync("bad\ud800.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.CreateTextAsync("bad\udc00.md", "", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.BrowseAsync(new string('x', 256), Ct));
        var deep = string.Concat(Enumerable.Repeat("x/", 64)) + "last";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.CreateTextAsync(deep, "", Ct));
        Assert.Equal("visible", File.ReadAllText(FileAt("bad\uFFFD.md")));
        var valid = await Project.CreateTextAsync("🦉.md", "owl", Ct);
        Assert.Equal("owl", (await Project.OpenTextAsync(valid.Path, Ct)).Text);
    }

    [Fact]
    public async Task DirectoryListingDoesNotExposePrivateFilesOrNestedRepositories()
    {
        Write("visible.cs", "source");
        Write(".env", "private");
        Write(".qwenpaw/projects.json", "{}");
        Write(".ssh/config", "private");
        Write("nested/.git/config", "config");
        Write("nested/child.md", "repo content");
        Write("submodule/.git", "gitdir: ../missing");
        Write("submodule/child.md", "submodule content");
        var root = await Project.BrowseAsync("", Ct);
        Assert.Equal("visible.cs", Assert.Single(root.Entries).Path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.BrowseAsync("nested", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync("nested/child.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.CreateTextAsync("submodule/new.md", "x", Ct));
        var selected = new GitProject(FileAt("nested"));
        Assert.Equal("repo content", (await selected.OpenTextAsync("child.md", Ct)).Text);
        var metadata = new GitProject(FileAt(".qwenpaw"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => metadata.OpenTextAsync("projects.json", Ct));
    }

    [Fact]
    public async Task ProjectWorkspaceAndCustomRulesApplyToEveryEntryAndNestedSelection()
    {
        var selection = new ProjectSelection(Root);
        Write("agent.json", "private");
        Write("agent.json.bak.old", "private backup");
        Write("MEMORY.md.bak", "private backup");
        Write("documents/config.json.bak", "private backup");
        Write("memory/entry.md", "private");
        Write(".notes.md", "hidden");
        Write("documents/visible.md", "ok");
        Write("documents/blocked.md", "blocked");
        Write("private/note.md", "private");
        static bool Protected(string path) => path is "private" or "documents/blocked.md" || path.StartsWith("private/", StringComparison.Ordinal);

        var root = selection.Open(isWorkspacePathProtected: Protected);
        Assert.Equal("documents", Assert.Single((await root.BrowseAsync("", Ct)).Entries).Name);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.OpenTextAsync("agent.json", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.OpenTextAsync("agent.json.bak.old", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.OpenTextAsync("MEMORY.md.bak", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.OpenTextAsync("memory/entry.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.CreateTextAsync("documents/blocked.md", "", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => root.BrowseAsync("private", Ct));

        selection.Select(FileAt("documents"));
        var docs = selection.Open(isWorkspacePathProtected: Protected);
        Assert.Equal("visible.md", Assert.Single((await docs.BrowseAsync("", Ct)).Entries).Path);
        Assert.Equal("ok", (await docs.OpenTextAsync("visible.md", Ct)).Text);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => docs.OpenTextAsync("blocked.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => docs.OpenTextAsync("config.json.bak", Ct));
        selection.Select(FileAt("memory"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => selection.Open().BrowseAsync("", Ct));
        selection.Select(FileAt("private"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            selection.Open(isWorkspacePathProtected: Protected).BrowseAsync("", Ct));
    }

    [Fact]
    public async Task OrdinaryProjectsDoNotInheritAnUnrelatedWorkspaceRule()
    {
        var selection = new ProjectSelection(Workspace);
        selection.Select(Root);
        var project = selection.Open(isWorkspacePathProtected: _ => true);
        Write("agent.json", "public source");
        Write("memory/entry.md", "project notes");
        Assert.Equal("public source", (await project.OpenTextAsync("agent.json", Ct)).Text);
        Assert.Equal("project notes", (await project.OpenTextAsync("memory/entry.md", Ct)).Text);
    }

    [Fact]
    public async Task SelectingAnAncestorDoesNotExposeItsNestedAgentWorkspace()
    {
        var agent = Directory.CreateDirectory(FileAt("agentroot"));
        var selection = new ProjectSelection(agent.FullName);
        Write("agentroot/visible.md", "note");
        Write("README.md", "project");
        selection.Select(Root);
        var broad = selection.Open();
        Assert.Equal("README.md", Assert.Single((await broad.BrowseAsync("", Ct)).Entries).Path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broad.OpenTextAsync("agentroot/visible.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broad.CreateTextAsync("agentroot/new.md", "", Ct));
    }

    [Fact]
    public async Task ManagedForkValidatesItsOwnerAndPreservesWorkspaceProtections()
    {
        await InitialCommitAsync();
        var selection = new ProjectSelection(Root);
        var fork = await Project.ForkAsync("monitor", Ct);
        var editor = selection.Open(fork: fork, isWorkspacePathProtected: path => path == "blocked.md");
        File.WriteAllText(Path.Combine(fork.Path, "agent.json"), "private");
        File.WriteAllText(Path.Combine(fork.Path, "blocked.md"), "blocked");
        Assert.Equal("notes.md", Assert.Single((await editor.BrowseAsync("", Ct)).Entries).Path);
        var file = await editor.OpenTextAsync("notes.md", Ct);
        await editor.SaveTextAsync(file, "edited fork", Ct);
        Assert.Equal("edited fork", File.ReadAllText(Path.Combine(fork.Path, "notes.md")));
        Assert.Equal("First line.\n", File.ReadAllText(FileAt("notes.md")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync("agent.json", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync("blocked.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync(".git", Ct));
        var standalone = new GitProject(fork.Path, agentWorkspace: true);
        Assert.Equal("edited fork", (await standalone.OpenTextAsync("notes.md", Ct)).Text);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => standalone.OpenTextAsync("agent.json", Ct));
        File.Delete(Path.Combine(fork.Path, ".git"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new GitProject(fork.Path).OpenTextAsync("notes.md", Ct));
    }

    [Fact]
    public async Task SymbolicLinksAndLateSubstitutionAreBlockedForReadWriteAndBrowse()
    {
        if (OperatingSystem.IsWindows())
            return;
        var outside = Path.Combine(Workspace, "notes.md");
        File.WriteAllText(outside, "same");
        Write("notes.md", "same");
        Write("docs/notes.md", "same");
        var file = await Project.OpenTextAsync("notes.md", Ct);
        var nested = await Project.OpenTextAsync("docs/notes.md", Ct);
        File.Delete(FileAt("notes.md"));
        File.CreateSymbolicLink(FileAt("notes.md"), outside);
        Directory.Move(FileAt("docs"), Local("moved"));
        Directory.CreateSymbolicLink(FileAt("docs"), Workspace);
        Assert.Empty((await Project.BrowseAsync("", Ct)).Entries);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync("notes.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.SaveTextAsync(file, "bad", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.BrowseAsync("docs", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.SaveTextAsync(nested, "bad", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.CreateTextAsync("docs/another.md", "", Ct));
        Assert.Equal("same", File.ReadAllText(outside));
        Assert.False(File.Exists(Path.Combine(Workspace, "another.md")));
    }

    [Fact]
    public async Task UnixRejectsHardLinksAndPipesBeforeOpeningTheirContents()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;
        var outside = Path.Combine(Workspace, "notes.md");
        File.WriteAllText(outside, "same");
        Assert.Equal(0, link(outside, FileAt("linked.md")));
        Assert.Equal(0, mkfifo(FileAt("pipe"), 0x180));
        Assert.Empty((await Project.BrowseAsync("", Ct)).Entries);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync("linked.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.OpenTextAsync("pipe", Ct));
    }

    [DllImport("libc")] private static extern int link(string existing, string target);
    [DllImport("libc")] private static extern int mkfifo(string path, int mode);
}
