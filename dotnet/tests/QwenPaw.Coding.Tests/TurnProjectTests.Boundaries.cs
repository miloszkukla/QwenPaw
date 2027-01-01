using System.Runtime.InteropServices;

namespace QwenPaw.Coding.Tests;

public sealed partial class TurnProjectTests
{
    [Fact]
    public void RejectsTheProfileOtherAgentsWorkspaceAndTheirAncestorsWithoutReadingSettings()
    {
        string nested = Directory.CreateDirectory(Path.Combine(other, "src")).FullName;
        foreach (var path in new[] { profile, agent, other, nested, Path.GetDirectoryName(agent)!, Directory.GetParent(profile)!.FullName })
            Assert.Throws<UnauthorizedAccessException>(() => Turn(path));
        var externalWorkspace = new ProjectSelection(Workspace);
        Assert.Throws<UnauthorizedAccessException>(() =>
            externalWorkspace.OpenForTurn(Workspace, profile, _ => false, () => true));
        Assert.Empty(Directory.GetFileSystemEntries(agent));
        string sibling = Directory.CreateDirectory(Local("profile-sources")).FullName;
        Assert.Equal(sibling, Turn(sibling).Root);
    }

    [Fact]
    public void InvalidHomeMissingAndAmbiguousRootsAreRejected()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (Path.IsPathFullyQualified(home)) Assert.Throws<UnauthorizedAccessException>(() => Turn(home));
        Assert.Throws<UnauthorizedAccessException>(() => Turn(Path.GetPathRoot(Root)!));
        Assert.Throws<ArgumentException>(() => Turn("relative"));
        Assert.Throws<ArgumentException>(() => Turn("//network/share"));
        Assert.Throws<DirectoryNotFoundException>(() => Turn(Local("missing")));
        Write("file.md", "data");
        Assert.Throws<DirectoryNotFoundException>(() => Turn(FileAt("file.md")));
        foreach (var ambiguous in new[]
        {
            Path.Combine(Root, "."), Path.Combine(Root, "..", Path.GetFileName(Root)),
            Path.Combine(Root, "not-present", ".."), Root + '.', Root + " ", Root + "\u202e",
            Path.Combine(Root, "subdir", "..", "..", "profile")
        })
            Assert.Throws<UnauthorizedAccessException>(() => Turn(ambiguous));
        Assert.Throws<ArgumentException>(() => selection.OpenForTurn(Root, ".", _ => false, () => true));
        Assert.Throws<DirectoryNotFoundException>(() => selection.OpenForTurn(Root, Local("gone"), _ => false, () => true));
        Assert.Throws<UnauthorizedAccessException>(() =>
            selection.OpenForTurn(Root, Path.Combine(profile, "."), _ => false, () => true));
        Assert.Throws<ArgumentNullException>(() => selection.OpenForTurn(Root, profile, null!, () => true));
        Assert.Throws<ArgumentNullException>(() => selection.OpenForTurn(Root, profile, _ => false, null!));
        Assert.Throws<ProjectFileConflictException>(() => Turn(selected: () => false));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData(".config/QwenPaw")]
    [InlineData(".codex/sessions")]
    [InlineData(".codex/worktrees/1234/sample")]
    [InlineData(".qwenpaw")]
    [InlineData(".qwenpaw.secret")]
    [InlineData(".qwenpaw/worktrees/review")]
    [InlineData(".copaw")]
    [InlineData("AppData/Roaming/QwenPaw")]
    [InlineData("AppData/Local/Temp/fake")]
    [InlineData("Library/Application Support")]
    [InlineData(".local/share")]
    [InlineData(".cache")]
    [InlineData(".ssh")]
    [InlineData(".AWS/credentials")]
    [InlineData(".git/objects")]
    [InlineData("secrets/source")]
    [InlineData("credentials.bak")]
    public async Task PrivateRootsAndNestedDirectoriesStayOffLimits(string relative)
    {
        Directory.CreateDirectory(FileAt(relative));
        string path = relative + "/fixture.md";
        Write(path, "synthetic");
        Assert.Throws<UnauthorizedAccessException>(() => Turn(FileAt(relative)));
        var editor = Turn();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.OpenTextAsync(path, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.BrowseAsync(relative, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.CreateTextAsync(relative + "/new.md", "bad", Ct));
        Assert.False(File.Exists(FileAt(relative + "/new.md")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryActivityDoesNotRevokeTheSameFolders(bool repository)
    {
        Write("sample.md", "Room A-635");
        var directories = new List<string> { Root, profile, agent };
        if (repository) directories.Add(Directory.CreateDirectory(FileAt(".git")).FullName);
        using var editor = Turn();
        foreach (var directory in directories)
        {
            File.WriteAllText(Path.Combine(directory, "activity.log"), "updated");
            if (OperatingSystem.IsWindows()) Directory.SetCreationTimeUtc(directory, DateTime.UtcNow.AddDays(-1));
        }
        Assert.Equal("Room A-635", (await editor.OpenTextAsync("sample.md", Ct)).Text);
        await editor.CreateTextAsync("other.md", "Room A-636", Ct);
        Assert.Equal("Room A-636", (await editor.OpenTextAsync("other.md", Ct)).Text);
    }

    [Fact]
    public async Task ClosingTheGrantDuringASelectionCheckPermanentlyRevokesIt()
    {
        Write("sample.md", "before");
        GitProject? editor = null;
        bool close = false;
        editor = Turn(selected: () =>
        {
            if (close) editor!.Dispose();
            return true;
        });
        using (editor)
        {
            var file = await editor.OpenTextAsync("sample.md", Ct);
            close = true;
            await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.SaveTextAsync(file, "after", Ct));
            close = false;
            await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.OpenTextAsync("sample.md", Ct));
        }
        using var fresh = Turn();
        Assert.Equal("before", (await fresh.OpenTextAsync("sample.md", Ct)).Text);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("profile")]
    [InlineData("workspace")]
    public async Task ReplacingAnyRootAtTheSamePathInvalidatesTheTurn(string name)
    {
        Write("source.md", "same");
        var editor = Turn();
        var file = await editor.OpenTextAsync("source.md", Ct);
        string previous = name switch { "profile" => profile, "workspace" => agent, _ => Root };
        Directory.Move(previous, Local("moved"));
        Directory.CreateDirectory(previous);
        if (name == "profile") Directory.CreateDirectory(agent);
        if (name == "source") Write("source.md", "same");
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.SaveTextAsync(file, "bad", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.CreateTextAsync("new.md", "bad", Ct));
        Assert.Equal("same", File.ReadAllText(FileAt("source.md")));
        Assert.False(File.Exists(FileAt("new.md")));
    }

    [Fact]
    public async Task MissingRootCannotBeRevivedAndMetadataIdentityChangesAreDetected()
    {
        var missing = Turn();
        Directory.Move(Root, Local("moved"));
        await Assert.ThrowsAnyAsync<IOException>(() => missing.BrowseAsync("", Ct));
        Directory.Move(Local("moved"), Root);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => missing.BrowseAsync("", Ct));

        var ordinary = Turn();
        Directory.CreateDirectory(FileAt(".git"));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => ordinary.BrowseAsync("", Ct));
        var repository = Turn();
        Directory.Move(FileAt(".git"), Local("old-metadata"));
        Directory.CreateDirectory(FileAt(".git"));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => repository.BrowseAsync("", Ct));
    }

    [Fact]
    public async Task LinkedRootsChildrenAndLateReplacementCannotExposeProfileData()
    {
        if (OperatingSystem.IsWindows()) return;
        var alias = Local("linked");
        Directory.CreateSymbolicLink(alias, Root);
        Directory.CreateDirectory(FileAt("src"));
        Assert.Throws<UnauthorizedAccessException>(() => Turn(alias));
        Assert.Throws<UnauthorizedAccessException>(() => Turn(Path.Combine(alias, "src")));
        Assert.Throws<UnauthorizedAccessException>(() => Turn(Path.Combine(alias, "..", Path.GetFileName(Root))));
        Directory.CreateSymbolicLink(Local("profile-link"), profile);
        Assert.Throws<UnauthorizedAccessException>(() =>
            selection.OpenForTurn(Root, Local("profile-link"), _ => false, () => true));

        string target = Path.Combine(other, "outside.md");
        File.WriteAllText(target, "only test data");
        Directory.CreateSymbolicLink(FileAt("nested"), other);
        File.CreateSymbolicLink(FileAt("linked.md"), target);
        Assert.Equal(0, link(target, FileAt("hard.md")));
        var turn = Turn();
        Assert.Equal("src", Assert.Single((await turn.BrowseAsync("", Ct)).Entries).Path);
        foreach (var path in new[] { "linked.md", "nested/outside.md", "hard.md" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.OpenTextAsync(path, Ct));
        Directory.Move(Root, Local("moved"));
        Directory.CreateSymbolicLink(Root, other);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.CreateTextAsync("bad.md", "bad", Ct));
        Assert.False(File.Exists(Path.Combine(other, "bad.md")));
        Assert.Equal("only test data", File.ReadAllText(target));
    }

    [DllImport("libc")] private static extern int link(string existing, string target);
}
