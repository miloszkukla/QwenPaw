using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Market;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed partial class SkillPoolArchiveTests : IDisposable
{
    private const string Area = ".qwenpaw/skill-pool-v1";
    private const string Catalog = Area + "/skill.json";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-pool-archive-");
    private string Source => Path.Combine(_root.FullName, "source");
    private string Target => Path.Combine(_root.FullName, "target");
    private string Archive => Path.Combine(_root.FullName, "pool.zip");
    private SkillPool Pool => new(Source);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Instructions(string name, int version, string text) =>
        $"---\nname: {name}\ndescription: Synthetic package\nversion: {version}\n---\n{text}\n";
    private static string Descriptor(string name) => $"{Area}/skills/{name}/SKILL.md";
    private static string History(string name) => $"{Area}/.qwenpaw/market-v1/{Hash(name)}.json";
    private static WorkspaceService Workspace(string root) =>
        new(Path.Combine(root, "workspaces", Hash("writer").ToLowerInvariant()));

    public SkillPoolArchiveTests()
    {
        using var store = new PawStore(Source);
        store.SaveProvider(new("local", "Local provider", ProviderKind.OpenAI, "local://qwenpaw", "local-model"));
        store.SaveAgent(new("writer", "Writer", "", "local", ToolsEnabled: true, ShellEnabled: true));
        store.SaveAgent(new("reader", "Reader", "", "local"));
    }

    private SkillPoolReview Publish(string name = "notebook", int version = 1, string? revision = null,
        string text = "Save a note.")
    {
        var pool = Pool;
        pool.Save(pool.PreviewSave(Instructions(name, version, text), revision));
        return pool.Inspect(name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullBackupKeepsPublishedAndRemovedRevisionsDisabledAndRebindsOnlyTheRestoredPool(bool trusted)
    {
        var previous = Publish();
        var current = Publish(version: 2, revision: previous.Revision, text: "Save a short note. 🐾");
        var removed = Publish("retired");
        var pool = Pool;
        pool.Remove(removed);
        var builtIn = pool.Save(pool.PreviewBuiltIn("make_plan", "zh"));
        var oldHistory = pool.History(current.Name);
        var activePath = History(current.Name);
        var original = File.ReadAllText(Path.Combine(Source, activePath));
        var workspace = Workspace(Source);
        var sync = pool.PreviewSync(current, [new("writer", workspace)], Token);
        Assert.Equal(SkillPoolStatus.Installed, Assert.Single(pool.Sync(sync, Token)).Status);
        workspace.SetSkillEnabled(current.Name, true);

        var snapshot = ProfileArchive.Export(Source, Archive, Token);
        var verified = ProfileArchive.Verify(Archive, Token);
        var restored = ProfileArchive.Restore(Archive, Target, trusted ? snapshot.Sha256 : null, Token);
        foreach (var report in new[] { snapshot, verified, restored })
        {
            Assert.Equal(2, report.SharedSkills);
            Assert.Equal(2, report.SharedSkillRevisions);
        }
        Assert.Equal(original, File.ReadAllText(Path.Combine(Source, activePath)));
        var rebound = JsonNode.Parse(File.ReadAllText(Path.Combine(Target, activePath)))!;
        var target = Path.Combine(Target, ".qwenpaw", "skill-pool-v1");
        Assert.Equal(Hash(OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target), rebound["Scope"]!.GetValue<string>());
        var copy = new SkillPool(Target);
        Assert.Equal(pool.List(), copy.List());
        Assert.All(copy.List(), item => Assert.False(item.Enabled));
        Assert.True(copy.Inspect(builtIn.Name).BuiltIn);
        Assert.Equal(current.Markdown, copy.Inspect(current.Name).Markdown);
        Assert.Equal(current.Revision, copy.Inspect(current.Name).Revision);
        Assert.NotEqual(current.Fingerprint, copy.Inspect(current.Name).Fingerprint);
        Assert.Equal(oldHistory, copy.History(current.Name));
        Assert.Equal(pool.History(removed.Name), copy.History(removed.Name));
        Assert.Equal(trusted, Assert.Single(Workspace(Target).ListSkills(), s => s.Name == current.Name).Enabled);
        using var store = new PawStore(Target);
        var agent = Assert.Single(store.Agents(), x => x.Id == "writer");
        Assert.Equal(trusted, agent.ToolsEnabled);
        Assert.Equal(trusted, agent.ShellEnabled);
        Assert.Throws<InvalidOperationException>(() => copy.Remove(current));
        Assert.False(copy.Save(copy.PreviewRollback(current.Name, previous.Revision, current.Revision)).Enabled);
        Assert.Equal(previous.Markdown, copy.Inspect(current.Name).Markdown);
        Assert.False(copy.Save(copy.PreviewRollback(removed.Name, removed.Revision)).Enabled);
        Assert.Equal(removed.Markdown, copy.Inspect(removed.Name).Markdown);
        Assert.Equal(current.Markdown, Workspace(Target).ReadSkill(current.Name));
        Assert.Equal(current.Markdown, pool.Inspect(current.Name).Markdown);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Target, Catalog)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(target));
        }
    }

    [Fact]
    public void AZipBasedPackageKeepsItsOriginalPackageDigestAndFiveEarlierVersions()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("SKILL.md").Open()))
            writer.Write(Instructions("notes", 8, "Read notes from the reviewed package."));
        var current = Publish("notes");
        for (int version = 2; version < 8; version++)
            current = Publish("notes", version, current.Revision);
        var pool = Pool;
        var archive = pool.PreviewArchive(stream.ToArray(), current.Revision);
        current = pool.Inspect(pool.Save(archive).Name);
        Assert.NotEqual(Hash(current.Markdown), current.Sha256);
        var report = ProfileArchive.Export(Source, Archive, Token);
        Assert.Equal(1, report.SharedSkills);
        Assert.Equal(5, report.SharedSkillRevisions);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        var copy = new SkillPool(Target);
        Assert.Equal(current.Sha256, copy.Inspect("notes").Sha256);
        Assert.Equal(pool.History("notes"), copy.History("notes"));
        Assert.Equal(new[] { "7", "6", "5", "4", "3" }, copy.History("notes").Select(item => item.Version));
    }

    [Fact]
    public void RemovedOnlyCatalogCanBeRestoredForExplicitRollback()
    {
        var entry = Publish();
        Pool.Remove(entry);
        var snapshot = ProfileArchive.Export(Source, Archive, Token);
        Assert.Equal(0, snapshot.SharedSkills);
        Assert.Equal(1, snapshot.SharedSkillRevisions);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        var restored = new SkillPool(Target);
        Assert.Empty(restored.List());
        Assert.Equal(entry.Revision, Assert.Single(restored.History(entry.Name)).Revision);
        Assert.False(restored.Save(restored.PreviewRollback(entry.Name, entry.Revision)).Enabled);
    }

    [Fact]
    public void OpeningAnUnusedPoolDoesNotRequireAPublishedManifest()
    {
        Assert.Empty(Pool.List());
        ProfileArchive.Export(Source, Archive, Token);
        var report = ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        Assert.Equal(0, report.SharedSkills);
        Assert.Equal(0, report.SharedSkillRevisions);
        Assert.Empty(new SkillPool(Target).List());
    }

    [Fact]
    public void EvenAnExplicitSelectionOfEveryAgentOmitsTheSharedCatalogAndRemovedHistory()
    {
        var shared = Publish("private-skill", text: "shared-only-marker");
        var old = Publish("removed-skill", text: "removed-only-marker");
        Pool.Remove(old);
        Workspace(Source).SaveSkill("agent-note", "Keep this local copy.");
        var backup = ProfileArchive.ExportAgents(Source, Archive, ["writer", "reader"], Token);
        Assert.Equal(0, backup.SharedSkills);
        Assert.Equal(0, backup.SharedSkillRevisions);
        using (var archive = ZipFile.OpenRead(Archive))
        {
            foreach (var file in archive.Entries)
            {
                Assert.DoesNotContain(Area, file.FullName);
                using var reader = new StreamReader(file.Open());
                string text = reader.ReadToEnd();
                Assert.DoesNotContain(shared.Name, text);
                Assert.DoesNotContain(old.Name, text);
                Assert.DoesNotContain("shared-only-marker", text);
                Assert.DoesNotContain("removed-only-marker", text);
            }
        }
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        Assert.False(Directory.Exists(Path.Combine(Target, Area)));
        Assert.Equal("Keep this local copy.", Workspace(Target).ReadSkill("agent-note"));
        Assert.Equal(2, new SkillPool(Source).List().Count + Pool.History(old.Name).Count);
    }

    [Fact]
    public void FullBackupExcludesOtherProfilePrivateStateAndPackageSidecars()
    {
        Publish();
        File.WriteAllText(Path.Combine(Source, ".qwenpaw", "private.json"), "owner-only");
        File.WriteAllText(Path.Combine(Source, Area, ".paw-incomplete.tmp"), "stale-write");
        File.WriteAllText(Path.Combine(Source, Area, "skills", "notebook", "helper.sh"), "skipped");
        var report = ProfileArchive.Export(Source, Archive, Token);
        Assert.Equal(1, report.SharedSkills);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        Assert.False(File.Exists(Path.Combine(Target, ".qwenpaw", "private.json")));
        Assert.False(File.Exists(Path.Combine(Target, Area, ".paw-incomplete.tmp")));
        Assert.False(File.Exists(Path.Combine(Target, Area, "skills", "notebook", "helper.sh")));
        Assert.Equal(3, Directory.EnumerateFiles(Path.Combine(Target, Area), "*", SearchOption.AllDirectories).Count());
    }

    public void Dispose() => _root.Delete(true);
}
