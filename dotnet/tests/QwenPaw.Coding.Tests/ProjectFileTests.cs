using System.Text;

namespace QwenPaw.Coding.Tests;

public sealed class ProjectFileTests : CodingFixture
{
    [Fact]
    public async Task PlainDirectoriesWorkWithoutInitializationOrGitOperations()
    {
        Write("src/hello.cs", "class Hello {}\r\n");
        Write("z.md", "Last");
        Write(".gitignore", "*.tmp\n");
        Write("a.md", "First");
        Write("目录/说明.md", "你好");
        var root = await Project.BrowseAsync(cancellationToken: Ct);
        Assert.Equal("", root.Directory);
        Assert.Null(root.Parent);
        Assert.False(root.Truncated);
        Assert.Equal(["src", "目录", ".gitignore", "a.md", "z.md"], root.Entries.Select(item => item.Name));
        Assert.All(root.Entries.Take(2), entry => Assert.True(entry.IsDirectory));
        Assert.All(root.Entries.Skip(2), entry => Assert.False(entry.IsDirectory));
        var folder = await Project.BrowseAsync("src", Ct);
        Assert.Equal("src", folder.Directory);
        Assert.Equal("", folder.Parent);
        Assert.Equal(new ProjectEntry("hello.cs", "src/hello.cs", false, 16), Assert.Single(folder.Entries));
        var current = await Project.OpenTextAsync("src/hello.cs", Ct);
        Assert.Equal("class Hello {}\n", current.Text);
        Assert.Equal("CRLF", current.LineEnding);
        var saved = await Project.SaveTextAsync(current, "class Edited {}\n", Ct);
        Assert.Equal("class Edited {}\n", saved.Text);
        Assert.Equal("class Edited {}\r\n", File.ReadAllText(FileAt("src/hello.cs")));
        var created = await Project.CreateTextAsync("目录/新建.md", "新文件 👩‍💻\n", Ct);
        Assert.Equal("UTF-8", created.EncodingName);
        Assert.Equal(Encoding.UTF8.GetBytes("新文件 👩‍💻\n"), File.ReadAllBytes(FileAt(created.Path)));
        Assert.False(Directory.Exists(FileAt(".git")));
        Assert.False(Directory.Exists(FileAt(".qwenpaw")));
    }

    [Fact]
    public async Task LocalEditorDoesNotRunGitEvenIfRepositoryHasHooksAndFilters()
    {
        await InitialCommitAsync();
        await GitAsync("config", "filter.custom.clean", "example-filter");
        await GitAsync("config", "core.hooksPath", "custom-hooks");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Project.StatusAsync(Ct));
        var opened = await Project.OpenTextAsync("notes.md", Ct);
        await Project.SaveTextAsync(opened, "Edited locally.\n", Ct);
        Assert.Equal("Edited locally.\n", File.ReadAllText(FileAt("notes.md")));
        var read = await Project.BrowseAsync(".", Ct);
        Assert.DoesNotContain(read.Entries, x => x.Name == ".git");
        Assert.Contains(read.Entries, x => x.Path == "notes.md");
    }

    [Theory]
    [InlineData("UTF-8", "LF", "\n")]
    [InlineData("UTF-8 BOM", "CRLF", "\r\n")]
    [InlineData("UTF-16 LE", "CR", "\r")]
    [InlineData("UTF-16 BE", "LF", "\n")]
    [InlineData("UTF-32 LE", "CRLF", "\r\n")]
    [InlineData("UTF-32 BE", "LF", "\n")]
    public async Task SaveRestoresUnicodeByteOrderPreambleAndEol(string name, string ending, string separator)
    {
        Encoding codec = name switch
        {
            "UTF-8" => new UTF8Encoding(false, true),
            "UTF-8 BOM" => new UTF8Encoding(true, true),
            "UTF-16 LE" => new UnicodeEncoding(false, true, true),
            "UTF-16 BE" => new UnicodeEncoding(true, true, true),
            "UTF-32 LE" => new UTF32Encoding(false, true, true),
            _ => new UTF32Encoding(true, true, true)
        };
        var first = Encoded($"项目{separator}☕{separator}No final break");
        File.WriteAllBytes(FileAt("file.md"), first);
        var opened = await Project.OpenTextAsync("file.md", Ct);
        Assert.Equal("项目\n☕\nNo final break", opened.Text);
        Assert.Equal(name, opened.EncodingName);
        Assert.Equal(first.Length, opened.ByteCount);
        Assert.Equal(ending, opened.LineEnding);
        var same = await Project.SaveTextAsync(opened, opened.Text, Ct);
        Assert.Same(opened, same);
        Assert.Equal(first, File.ReadAllBytes(FileAt("file.md")));
        var edited = await Project.SaveTextAsync(opened, "🟠\r\nchanged\r\n", Ct);
        Assert.Equal(Encoded($"🟠{separator}changed{separator}"), File.ReadAllBytes(FileAt("file.md")));
        Assert.Equal("🟠\nchanged\n", edited.Text);
        Assert.Equal(name, edited.EncodingName);
        Assert.Equal(ending, edited.LineEnding);
        var fresh = await Project.OpenTextAsync("file.md", Ct);
        Assert.Equal(fresh.ByteCount, edited.ByteCount);
        Assert.Equal(fresh.Text, edited.Text);

        byte[] Encoded(string value) => [.. codec.GetPreamble(), .. codec.GetBytes(value)];
    }

    [Fact]
    public async Task MixedLineEndingsSurviveEditsAndNewLinesFollowThePreferredStyle()
    {
        Write("mixed.md", "one\r\ntwo\nthree\rfour\r\n");
        var first = await Project.OpenTextAsync("mixed.md", Ct);
        Assert.Equal("Mixed", first.LineEnding);
        Assert.Equal("one\ntwo\nthree\nfour\n", first.Text);
        var next = await Project.SaveTextAsync(first, "one\nTWO\nthree\nfour\n", Ct);
        Assert.Equal("one\r\nTWO\nthree\rfour\r\n", File.ReadAllText(FileAt("mixed.md")));
        next = await Project.SaveTextAsync(next, "one\nextra\nTWO\nthree\nfour\n", Ct);
        Assert.Equal("one\r\nextra\r\nTWO\nthree\rfour\r\n", File.ReadAllText(FileAt("mixed.md")));
        await Project.SaveTextAsync(next, "one\nTWO\nthree\nfour\n", Ct);
        Assert.Equal("one\r\nTWO\nthree\rfour\r\n", File.ReadAllText(FileAt("mixed.md")));
    }

    [Fact]
    public async Task EmptyFilesAndPreambleOnlyFilesRoundTrip()
    {
        var empty = await Project.CreateTextAsync("notes.md", "", Ct);
        Assert.Equal(0, empty.ByteCount);
        Assert.Equal("None", empty.LineEnding);
        var populated = await Project.SaveTextAsync(empty, "hello\n", Ct);
        Assert.Equal("LF", populated.LineEnding);
        File.WriteAllBytes(FileAt("bom.md"), Encoding.Unicode.GetPreamble());
        var bom = await Project.OpenTextAsync("bom.md", Ct);
        Assert.Equal("UTF-16 LE", bom.EncodingName);
        Assert.Empty(bom.Text);
        await Project.SaveTextAsync(bom, "Ω", Ct);
        Assert.Equal(new byte[] { 0xFF, 0xFE, 0xA9, 0x03 }, File.ReadAllBytes(FileAt("bom.md")));
    }

    [Fact]
    public async Task SavePreservesExecutablePermissionsAndRejectsReadOnlyFiles()
    {
        if (OperatingSystem.IsWindows())
            return;
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Write("build.sh", "echo old\n");
        File.SetUnixFileMode(FileAt("build.sh"), mode);
        var script = await Project.OpenTextAsync("build.sh", Ct);
        var updated = await Project.SaveTextAsync(script, "echo new\n", Ct);
        Assert.Equal(mode, File.GetUnixFileMode(FileAt("build.sh")));
        File.SetUnixFileMode(FileAt("build.sh"), UnixFileMode.UserRead);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Project.SaveTextAsync(updated, "replace\n", Ct));
        Assert.Equal("echo new\n", File.ReadAllText(FileAt("build.sh")));
    }

    [Fact]
    public async Task BoundedDirectoryListingAndSlashSeparatedParents()
    {
        for (var i = 0; i < GitProject.MaximumDirectoryEntries + 1; i++)
            Write($"a/b/{i:0000}.md", "");
        var page = await Project.BrowseAsync("a/b", Ct);
        Assert.Equal("a", page.Parent);
        Assert.Equal("a/b", page.Directory);
        Assert.True(page.Truncated);
        Assert.Equal(GitProject.MaximumDirectoryEntries, page.Entries.Count);
        Assert.Equal("a/b/0000.md", page.Entries[0].Path);
        Assert.Equal("a/b/0511.md", page.Entries[^1].Path);
    }
}
