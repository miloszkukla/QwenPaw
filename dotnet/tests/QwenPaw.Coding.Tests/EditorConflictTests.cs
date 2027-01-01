using System.Text;

namespace QwenPaw.Coding.Tests;

public sealed class EditorConflictTests : CodingFixture
{
    [Fact]
    public async Task SameLengthSameTimestampChangeConflictsAndDoesNotDiscardTheOtherEdit()
    {
        Write("notes.md", "old\n");
        var snapshot = await Project.OpenTextAsync("notes.md", Ct);
        var timestamp = File.GetLastWriteTimeUtc(FileAt("notes.md"));
        Write("notes.md", "new\n");
        File.SetLastWriteTimeUtc(FileAt("notes.md"), timestamp);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(snapshot, "ours\n", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(snapshot, "old\n", Ct));
        Assert.Equal("new\n", File.ReadAllText(FileAt("notes.md")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task PreambleOnlyChangesAndDeletedFilesAreConflicts()
    {
        Write("notes.md", "same");
        var snapshot = await Project.OpenTextAsync("notes.md", Ct);
        File.WriteAllText(FileAt("notes.md"), "same", new UTF8Encoding(true));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(snapshot, "updated", Ct));
        File.Delete(FileAt("notes.md"));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(snapshot, "updated", Ct));
        Assert.False(File.Exists(FileAt("notes.md")));
    }

    [Fact]
    public async Task CreationNeverOverwritesOrCreatesMissingParents()
    {
        await Project.CreateTextAsync("hello.md", "fresh", Ct);
        await Assert.ThrowsAnyAsync<IOException>(() => Project.CreateTextAsync("hello.md", "duplicate", Ct));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Project.CreateTextAsync("missing/hello.md", "x", Ct));
        Assert.Equal("fresh", File.ReadAllText(FileAt("hello.md")));
        Assert.False(Directory.Exists(FileAt("missing")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task ChangedProjectAndChatScopeInvalidateSnapshotsAndCreateRequests()
    {
        var selection = new ProjectSelection(Workspace);
        selection.Select(Root);
        var selected = selection.Open("chat");
        Write("notes.md", "same");
        File.WriteAllText(Path.Combine(Workspace, "notes.md"), "same");
        var original = await selected.OpenTextAsync("notes.md", Ct);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => selection.Open("other").SaveTextAsync(original, "other", Ct));
        selection.Select(Workspace, chatId: "chat");
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => selected.SaveTextAsync(original, "stale", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => selected.CreateTextAsync("new.md", "stale", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => selection.Open("chat").SaveTextAsync(original, "wrong", Ct));
        Assert.Equal("same", File.ReadAllText(FileAt("notes.md")));
        Assert.Equal("same", File.ReadAllText(Path.Combine(Workspace, "notes.md")));
        Assert.False(File.Exists(FileAt("new.md")));
    }

    [Fact]
    public async Task ProtectedPathChangesAreRecheckedWhenSaving()
    {
        var selection = new ProjectSelection(Root);
        var allowed = true;
        var editor = selection.Open(isWorkspacePathProtected: _ => !allowed);
        var file = await editor.CreateTextAsync("report.md", "old", Ct);
        allowed = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => editor.SaveTextAsync(file, "new", Ct));
        Assert.Equal("old", File.ReadAllText(FileAt("report.md")));
    }

    [Fact]
    public async Task LateExternalWriteAfterTemporaryFlushWinsAndTemporaryFileIsRemoved()
    {
        var editor = new ProjectSelection(Root).Open(isWorkspacePathProtected: _ =>
        {
            if (Directory.EnumerateFiles(Root, ".qwenpaw-edit-*.tmp").Any())
                Write("report.md", "external");
            return false;
        });
        Write("report.md", "old");
        var file = await editor.OpenTextAsync("report.md", Ct);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.SaveTextAsync(file, "local", Ct));
        Assert.Equal("external", File.ReadAllText(FileAt("report.md")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task CancellationBeforePublicationPreservesExistingFilesAndLeavesNoTemporaryEntries()
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var editor = new ProjectSelection(Root).Open(isWorkspacePathProtected: _ =>
        {
            if (Directory.EnumerateFiles(Root, ".qwenpaw-edit-*.tmp").Any())
                owner.Cancel();
            return false;
        });
        Write("report.md", "original");
        var file = await editor.OpenTextAsync("report.md", owner.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.SaveTextAsync(file, "changed", owner.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.BrowseAsync("", owner.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.OpenTextAsync("report.md", owner.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.CreateTextAsync("new.md", "text", owner.Token));
        Assert.Equal("original", File.ReadAllText(FileAt("report.md")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task CompetingEditorsCannotBothSaveTheSameOriginal()
    {
        Write("notes.md", "initial");
        var opened = await Project.OpenTextAsync("notes.md", Ct);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            try
            {
                return await new GitProject(Root).SaveTextAsync(opened, $"edit {index}", Ct);
            }
            catch (ProjectFileConflictException)
            {
                return null;
            }
        }));
        var saved = Assert.Single(outcomes, item => item != null)!;
        Assert.Equal(saved.Text, File.ReadAllText(FileAt("notes.md")));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task BinaryMalformedAndOversizedInputDoesNotReplaceAnySourceFile()
    {
        var invalid = new byte[][] { [0, 1, 2], [0xC0, 0x80], [0xFF, 0xFE, 0x01], [0xEF, 0xBB, 0xBF, 0xFF] };
        foreach (var bytes in invalid)
        {
            File.WriteAllBytes(FileAt("invalid.md"), bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => Project.OpenTextAsync("invalid.md", Ct));
            Assert.Equal(bytes, File.ReadAllBytes(FileAt("invalid.md")));
        }
        var exact = new string('a', GitProject.MaximumTextBytes);
        var file = await Project.CreateTextAsync("size.md", exact, Ct);
        Assert.Equal(exact.Length, file.ByteCount);
        await Assert.ThrowsAsync<InvalidDataException>(() => Project.SaveTextAsync(file, exact + "b", Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => Project.SaveTextAsync(file, new string('龙', 400000), Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => Project.SaveTextAsync(file, "bad\0input", Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => Project.SaveTextAsync(file, new string('\ud800', 1), Ct));
        Assert.Equal(exact, File.ReadAllText(FileAt("size.md")));
        File.AppendAllText(FileAt("size.md"), "b");
        await Assert.ThrowsAsync<InvalidDataException>(() => Project.OpenTextAsync("size.md", Ct));
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => Project.SaveTextAsync(file, "new", Ct));
    }
}
