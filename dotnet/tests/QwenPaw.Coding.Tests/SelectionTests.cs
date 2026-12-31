namespace QwenPaw.Coding.Tests;

public sealed class SelectionTests : CodingFixture
{
    [Fact]
    public void AgentDefaultsAndChatOverridesPersistIndependently()
    {
        var state = new ProjectSelection(Workspace);
        var initial = state.Get("first");
        Assert.False(initial.Enabled);
        Assert.True(initial.Primary.IsWorkspace);
        Assert.Equal("workspace_fallback", initial.Source);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace));

        string docs = Directory.CreateDirectory(Local("docs")).FullName;
        state.SetEnabled(true);
        state.SetProjects([new(Root, " App "), new(docs, "Reference"), new(Root, "duplicate")]);
        state.Select(docs, chatId: "first");
        var reopened = new ProjectSelection(Workspace);
        Assert.Equal("agent", reopened.Get().Source);
        Assert.Equal("session", reopened.Get("first").Source);
        Assert.Equal(docs, Assert.Single(reopened.Get("first").Projects).Path);
        var inherited = reopened.Get("other");
        Assert.Equal("inherited", inherited.Source);
        Assert.Equal(2, inherited.Projects.Count);
        Assert.Equal("App", inherited.Primary.Label);
        Assert.True(inherited.Enabled);
        Assert.Equal(Root, reopened.Open("other").Root);
        reopened.Clear("first");
        Assert.Equal(Root, state.Get("first").Primary.Path);
        reopened.Select(docs);
        Assert.Equal("Reference", state.Get().Primary.Label);
        Assert.Equal(Root, state.Get().Projects[1].Path);
        reopened.Clear();
        Assert.Equal(Workspace, state.Get("first").Primary.Path);
        Assert.True(state.Get().Enabled);
    }

    [Fact]
    public void MissingPrimaryRemainsSelectedAfterRestart()
    {
        var state = new ProjectSelection(Workspace);
        state.Select(Root);
        Directory.Delete(Root);
        var reopened = new ProjectSelection(Workspace);
        Assert.Equal(Root, reopened.Get().Primary.Path);
        Assert.False(reopened.Get().Primary.Exists);
        Assert.Throws<DirectoryNotFoundException>(() => reopened.Open());
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void MarksNearestNestedRootAndEnforcesCountAndLabelLimits()
    {
        string docs = Directory.CreateDirectory(FileAt("docs")).FullName;
        string samples = Directory.CreateDirectory(FileAt("docs/examples")).FullName;
        var state = new ProjectSelection(Workspace);
        state.SetProjects([new(samples), new(Root), new(docs)]);
        Assert.Equal(docs, state.Get().Primary.NestedWith);
        Assert.Equal(Root, state.Get().Projects[2].NestedWith);
        Assert.Throws<ArgumentException>(() => state.SetProjects([]));
        Assert.Throws<ArgumentException>(() => state.Select(docs, new string('x', 51)));
        Assert.Throws<ArgumentException>(() => state.Select(docs, chatId: " "));
        Assert.Throws<ArgumentException>(() => state.SetProjects(Enumerable.Range(0, 11)
            .Select(i => new ProjectRoot(Directory.CreateDirectory(Local($"item{i}")).FullName))));
        Assert.Equal(samples, state.Get().Primary.Path);
    }

    [Fact]
    public void RejectsRelativeFilesystemAndMetadataRoots()
    {
        Assert.Throws<ArgumentException>(() => new GitProject("."));
        Assert.Throws<UnauthorizedAccessException>(() => new GitProject(Path.GetPathRoot(Workspace)!));
        string metadata = Directory.CreateDirectory(FileAt(".git/objects")).FullName;
        Assert.Throws<UnauthorizedAccessException>(() => new GitProject(metadata));
    }

    [Fact]
    public void CorruptSettingsCannotSilentlyRebindProjects()
    {
        var state = new ProjectSelection(Workspace);
        state.Select(Root);
        string file = Path.Combine(Workspace, ".qwenpaw", "projects.json");
        File.WriteAllText(file, """{"Enabled":true,"Enabled":false}""");
        Assert.Throws<InvalidDataException>(() => state.Get());
        Assert.Throws<InvalidDataException>(() => state.Select(Workspace));
        Assert.Contains("true", File.ReadAllText(file));
    }

    [Fact]
    public void RejectsSymlinkedConfigurationAndPaths()
    {
        if (OperatingSystem.IsWindows())
            return;
        var state = new ProjectSelection(Workspace);
        Directory.CreateSymbolicLink(Path.Combine(Workspace, ".qwenpaw"), Root);
        Assert.Throws<UnauthorizedAccessException>(() => state.SetEnabled(true));
        Assert.False(File.Exists(FileAt("projects.json")));
        string alias = Local("linked-repository");
        Directory.CreateSymbolicLink(alias, Root);
        Assert.Throws<UnauthorizedAccessException>(() => new GitProject(alias));
    }
}
