using System.Text;
using System.Text.Json.Nodes;
using QwenPaw.Market;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed partial class SkillPoolArchiveTests
{
    private void RejectSource()
    {
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
        Assert.Empty(Directory.EnumerateDirectories(_root.FullName, ".qwenpaw-transfer-*"));
    }

    [Theory]
    [InlineData(".qwenpaw")]
    [InlineData(Area)]
    [InlineData(Area + "/skills")]
    [InlineData(Area + "/skills/notebook")]
    [InlineData(Area + "/.qwenpaw")]
    [InlineData(Area + "/.qwenpaw/market-v1")]
    [InlineData(Area + "/skills/notebook/SKILL.md")]
    [InlineData(Catalog)]
    [InlineData("history")]
    [InlineData("dangling")]
    public void FullExportRejectsLinkedFilesAndAncestorsWhileAgentSelectionSkipsThePool(string part)
    {
        if (OperatingSystem.IsWindows()) return;
        Publish();
        var original = part switch
        {
            "history" => History("notebook"),
            "dangling" => Area + "/unrelated",
            _ => part
        };
        var path = Path.Combine(Source, original);
        var outside = Path.Combine(_root.FullName, "outside");
        if (Directory.Exists(path))
        {
            Directory.Move(path, outside);
            Directory.CreateSymbolicLink(path, outside);
        }
        else
        {
            if (File.Exists(path)) File.Move(path, outside);
            File.CreateSymbolicLink(path, outside);
        }
        RejectSource();
        var report = ProfileArchive.ExportAgents(Source, Archive, ["writer"], Token);
        Assert.Equal(0, report.SharedSkills);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        Assert.False(Directory.Exists(Path.Combine(Target, Area)));
    }

    [Theory]
    [InlineData("missing-manifest")]
    [InlineData("missing-entry")]
    [InlineData("missing-history")]
    [InlineData("edited")]
    [InlineData("wrong-encoding")]
    [InlineData("empty-folder")]
    [InlineData("lost-removed-history")]
    [InlineData("foreign-history")]
    [InlineData("renamed-history")]
    [InlineData("history-is-directory")]
    public void StaleCatalogsAndForeignOrMissingHistoryCannotProducePartialBackups(string mutation)
    {
        var current = Publish();
        string history = Path.Combine(Source, History(current.Name));
        string descriptor = Path.Combine(Source, Descriptor(current.Name));
        switch (mutation)
        {
            case "missing-manifest": File.Delete(Path.Combine(Source, Catalog)); break;
            case "missing-entry": File.Delete(descriptor); break;
            case "missing-history": File.Delete(history); break;
            case "edited": File.AppendAllText(descriptor, "Changed outside the pool."); break;
            case "wrong-encoding": File.WriteAllText(descriptor, current.Markdown, Encoding.Unicode); break;
            case "empty-folder": Directory.CreateDirectory(Path.Combine(Source, Area, "skills", "empty")); break;
            case "lost-removed-history":
                Pool.Remove(current);
                File.Delete(history);
                break;
            case "foreign-history":
                var external = Path.Combine(_root.FullName, "another-profile");
                var another = new SkillPool(external);
                another.Save(another.PreviewSave(current.Markdown));
                File.Copy(Path.Combine(external, History(current.Name)), history, overwrite: true);
                break;
            case "renamed-history":
                File.Move(history, Path.Combine(Source, History("other")));
                break;
            case "history-is-directory":
                File.Delete(history);
                Directory.CreateDirectory(history);
                break;
        }
        RejectSource();
    }

    [Fact]
    public void AnInterruptedUpdateMustSettleBeforeExportEvenIfTheOlderVersionIsStillReadable()
    {
        var original = Publish();
        var catalog = Path.Combine(Source, Catalog);
        var descriptor = Path.Combine(Source, Descriptor(original.Name));
        var before = File.ReadAllBytes(catalog);
        Publish(version: 2, revision: original.Revision);
        File.WriteAllBytes(catalog, before);
        File.WriteAllText(descriptor, original.Markdown);
        Assert.Equal(original.Revision, Pool.Inspect(original.Name).Revision);
        RejectSource();
        Assert.Equal(original.Revision, Pool.Inspect(original.Name).Revision);
    }

    [Theory]
    [InlineData("catalog", 1024 * 1024)]
    [InlineData("descriptor", 256 * 1024)]
    [InlineData("history", 8 * 1024 * 1024)]
    public void SourceAndArchiveMemberSizesAreBoundedBeforeParsing(string part, int limit)
    {
        CreateWithHistory();
        var relative = part switch
        {
            "catalog" => Catalog,
            "descriptor" => Descriptor("notebook"),
            _ => History("notebook")
        };
        EditArchive((_, index) => FileRecord(index, relative)["Length"] = limit + 1);
        var invalid = Assert.Throws<InvalidDataException>(() => ProfileArchive.Verify(Archive, Token));
        Assert.Contains("Invalid member", invalid.Message);
        File.Delete(Archive);
        using (var file = File.OpenWrite(Path.Combine(Source, relative))) file.SetLength(limit + 1);
        var source = Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Archive, Token));
        Assert.Contains("transfer limits", source.Message);
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void MaximumSizeUtf8InstructionsRoundTrip()
    {
        const int limit = 256 * 1024;
        const string line = "Keep each note under one paragraph.\n";
        string text = Instructions("long-notes", 1, "Read notes. 見");
        var markdown = text + string.Concat(Enumerable.Repeat(line, (limit - text.Length) / line.Length + 1))
            [..(limit - Encoding.UTF8.GetByteCount(text))];
        Assert.Equal(limit, Encoding.UTF8.GetByteCount(markdown));
        var pool = Pool;
        pool.Save(pool.PreviewSave(markdown));
        ProfileArchive.Export(Source, Archive, Token);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        Assert.Equal(markdown, new SkillPool(Target).Inspect("long-notes").Markdown);
    }

    [Theory]
    [InlineData("builtin-en-unknown")]
    [InlineData("builtin-en-make_plan")]
    public void UnrelatedPackagesCannotMasqueradeAsInstalledBuiltIns(string name)
    {
        var pool = Pool;
        var market = new SkillMarket(new WorkspaceService(Path.Combine(Source, Area)));
        var bundled = pool.PreviewBuiltIn("make_plan");
        var text = bundled.Markdown.Replace(bundled.Name, name, StringComparison.Ordinal) + "\nDifferent instructions.";
        market.Install(market.PreviewMarkdown(text));
        Assert.True(Assert.Single(pool.List()).BuiltIn);
        RejectSource();
    }

    [Fact]
    public void TheManifestCannotHideAdditionalSkillsBeyondTheWorkspaceListingLimit()
    {
        Publish();
        ProfileArchive.Export(Source, Archive, Token);
        EditArchive((zip, index) => EditMember(zip, index, Catalog, root =>
        {
            JsonObject entries = root["skills"]!.AsObject();
            for (int i = 0; i < 256; i++)
                entries.Add($"additional{i}", entries["notebook"]!.DeepClone());
        }));
        var invalid = Assert.Throws<InvalidDataException>(() => ProfileArchive.Verify(Archive, Token));
        Assert.Contains("Invalid shared skill catalog", invalid.Message);
    }
}
