using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Market.Tests;

public sealed class MarketBoundaryTests : MarketFixture
{
    [Fact]
    public async Task PrivateHistoryIsExcludedFromWorkspaceToolsAndDownloads()
    {
        const string marker = "HISTORY-MARKER-3ac16d";
        var first = Market.Install(Market.PreviewMarkdown(Instructions("1", marker)));
        Market.Update(Market.PreviewMarkdown(Instructions("2", "Current text")));
        string path = Assert.Single(Directory.GetFiles(Path.Combine(Workspace.Root, ".qwenpaw", "market-v1")));
        string relative = Path.GetRelativePath(Workspace.Root, path).Replace('\\', '/');
        Assert.Contains(marker, await File.ReadAllTextAsync(path, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadBytesAsync(relative, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadTextAsync(relative, Ct));

        Task<ChatMessage> Invoke(string tool, object payload) =>
            Workspace.ExecuteAsync(new ToolCall("check", tool, JsonSerializer.Serialize(payload)), Ct);

        Assert.True((await Invoke("read_file", new { file_path = relative })).IsError);
        Assert.True((await Invoke("write_file", new { file_path = relative, content = "replaced" })).IsError);
        Assert.True((await Invoke("list_files", new { path = ".qwenpaw/market-v1" })).IsError);
        var all = await Invoke("list_files", new { recursive = true });
        var glob = await Invoke("glob_search", new { pattern = "**/*.json" });
        var search = await Invoke("grep_search", new { pattern = marker });
        Assert.False(all.IsError);
        Assert.False(glob.IsError);
        Assert.False(search.IsError);
        Assert.DoesNotContain("market-v1", all.Text + glob.Text + search.Text);
        Assert.DoesNotContain(marker, search.Text);
        Assert.Contains(marker, Market.PreviewRollback(first.Name, first.Revision).Markdown);
    }

    [Fact]
    public async Task ArchivePickerCannotFollowLinkedParents()
    {
        if (OperatingSystem.IsWindows()) return;
        string original = LocalPath("outside");
        Directory.CreateDirectory(original);
        await File.WriteAllBytesAsync(Path.Combine(original, "selected.zip"), Zip(("SKILL.md", Instructions())), Ct);
        Directory.CreateSymbolicLink(LocalPath("alias"), original);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Market.PreviewArchiveAsync(Path.Combine(LocalPath("alias"), "selected.zip"), Ct));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));
    }

    [Fact]
    public void ParentLinkCannotRedirectAnInstallOrCreateFoldersOutsideTheWorkspace()
    {
        if (OperatingSystem.IsWindows()) return;
        var review = Market.PreviewMarkdown(Instructions());
        var outside = Directory.CreateDirectory(LocalPath("outside"));
        Directory.CreateSymbolicLink(Path.Combine(Workspace.Root, ".qwenpaw"), outside.FullName);
        Assert.Throws<UnauthorizedAccessException>(() => Market.Install(review));
        Assert.Empty(outside.EnumerateFileSystemInfos());
        Assert.Empty(Market.ListInstalled("notebook"));
    }

    [Fact]
    public void ALinkedHistoryFileStopsRemovalAndKeepsTheOriginalUntouched()
    {
        if (OperatingSystem.IsWindows()) return;
        var skill = Market.Install(Market.PreviewMarkdown(Instructions()));
        var review = Market.PreviewRemoval(skill.Name);
        string file = Assert.Single(Directory.GetFiles(Path.Combine(Workspace.Root, ".qwenpaw", "market-v1")));
        string outside = LocalPath("original.json");
        File.Move(file, outside);
        string expected = File.ReadAllText(outside);
        File.CreateSymbolicLink(file, outside);
        Assert.Throws<UnauthorizedAccessException>(() => Market.Uninstall(review));
        Assert.Equal(expected, File.ReadAllText(outside));
        Assert.Equal(skill, Assert.Single(Market.ListInstalled(skill.Name)));
    }

    [Fact]
    public void ALinkedSkillCannotBeReadOrReplacedAsPartOfAMarketUpdate()
    {
        if (OperatingSystem.IsWindows()) return;
        var skill = Market.Install(Market.PreviewMarkdown(Instructions()));
        var review = Market.PreviewMarkdown(Instructions("2"));
        string installed = Path.Combine(Workspace.Root, "skills", skill.Name, "SKILL.md");
        string outside = LocalPath("outside.md");
        File.Move(installed, outside);
        File.CreateSymbolicLink(installed, outside);
        Assert.Throws<UnauthorizedAccessException>(() => Market.Update(review));
        Assert.Equal(Instructions(), File.ReadAllText(outside));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewRemoval(skill.Name));
    }

    [Theory]
    [InlineData("docs", "docs/file.md")]
    [InlineData("docs/file.md", "docs")]
    [InlineData("docs/file.md", "Docs/guide.md")]
    [InlineData("docs/\u200bguide.md", "docs/guide.md")]
    [InlineData("docs/\uff0eguide.md", "docs/guide.md")]
    [InlineData("SKILL.md/other", "other.md")]
    [InlineData("folder/ note", "folder/note")]
    public void AmbiguousMemberHierarchiesAreRejected(string a, string b)
    {
        byte[] zip = Zip(("SKILL.md", Instructions()), (a, "one"), (b, "two"));
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(zip));
    }

    [Fact]
    public void ChecksCrcEvenWhenASkippedFileWouldNeverBeWritten()
    {
        byte[] zip = Zip(("SKILL.md", Instructions()), ("scripts/helper.sh", "synthetic"));
        int entry = zip.AsSpan().LastIndexOf("PK\u0001\u0002"u8);
        Assert.True(entry >= 0);
        zip[entry + 16] ^= 0x80;
        Assert.Throws<InvalidDataException>(() => Market.PreviewArchive(zip));
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));
    }

    [Fact]
    public void InvalidManifestClaimsCannotTurnAuthoredContentIntoAManagedSkill()
    {
        var current = Market.Install(Market.PreviewMarkdown(Instructions()));
        string manifest = Path.Combine(Workspace.Root, "skill.json");
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!;
        var package = data["skills"]![current.Name]!["package"]!;
        package["Source"] = "file:///untrusted";
        package["Slug"] = "../../outside";
        File.WriteAllText(manifest, data.ToJsonString());
        var visible = Assert.Single(Market.ListInstalled(current.Name));
        Assert.False(visible.Managed);
        Assert.Equal("custom", visible.Source);
        Assert.Throws<InvalidOperationException>(() => Market.Remove(current.Name));
        Assert.Equal(Instructions(), Workspace.ReadSkill(current.Name));
    }
}
