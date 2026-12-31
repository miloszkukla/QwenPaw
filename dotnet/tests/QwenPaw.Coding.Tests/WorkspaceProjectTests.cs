namespace QwenPaw.Coding.Tests;

public sealed class WorkspaceProjectTests : CodingFixture
{
    [Fact]
    public async Task InitializingAnAgentWorkspaceKeepsPrivateStateOutOfAllFilesActions()
    {
        var selection = new ProjectSelection(Workspace);
        selection.SetEnabled(true);
        var project = selection.Open();
        File.WriteAllText(Path.Combine(Workspace, ".gitignore"), "external/\n");
        await project.InitializeAsync(Ct);
        File.WriteAllText(Path.Combine(Workspace, "agent.json"), "{}");
        File.WriteAllText(Path.Combine(Workspace, "MEMORY.md"), "Personal notes.");
        File.WriteAllText(Path.Combine(Workspace, ".env"), "Local environment.");
        Directory.CreateDirectory(Path.Combine(Workspace, "sessions"));
        File.WriteAllText(Path.Combine(Workspace, "sessions", "chat.json"), "{}");
        File.WriteAllText(Path.Combine(Workspace, "report.md"), "Public note.");

        await project.StageAllAsync(Ct);
        var changes = (await project.StatusAsync(Ct)).Changes;
        Assert.Equal([".gitignore", "report.md"], changes.Select(c => c.Path));
        Assert.All(changes, c => Assert.True(c.Staged));
        Assert.Equal("external/\n", File.ReadAllText(Path.Combine(Workspace, ".gitignore")));
        string local = File.ReadAllText(Path.Combine(Workspace, ".git", "info", "exclude"));
        Assert.Contains("/agent.json", local);
        Assert.Contains("/sessions", local);
        Assert.Contains(".qwenpaw/", local);
    }

    [Fact]
    public async Task ExistingWorkspaceRepositoriesAreProtectedWithoutOverwritingTheirRules()
    {
        await GitAsync("init", "--initial-branch=main");
        var selection = new ProjectSelection(Root);
        var before = File.ReadAllBytes(FileAt(".git/info/exclude"));
        Write("agent.json", "{}");
        Write("memory/entry.md", "Confidential.");
        Write("public.md", "Shared.");
        var project = selection.Open();
        await project.StageAllAsync(Ct);
        Assert.Equal(new ChangedFile("public.md", "A", true), Assert.Single((await project.StatusAsync(Ct)).Changes));
        Assert.Equal(before, File.ReadAllBytes(FileAt(".git/info/exclude")));
    }

    [Fact]
    public async Task OrdinaryProjectsCanStillTrackFilesNamedLikeAgentState()
    {
        var selection = new ProjectSelection(Workspace);
        selection.Select(Root);
        var project = selection.Open();
        await project.InitializeAsync(Ct);
        Write("memory/algorithm.md", "Application source.");
        Write("agent.json", "{}");
        Write(".env", "Local environment.");
        await project.StageAllAsync(Ct);
        Assert.Equal(["agent.json", "memory/algorithm.md"], (await project.StatusAsync(Ct)).Changes.Select(c => c.Path));
    }
}
