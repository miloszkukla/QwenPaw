using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Checkpoints;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed class TransferPolicyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-app-policy-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Combine(_root, "source");
    private string Archive => Path.Combine(_root, "profile.zip");
    private string Target => Path.Combine(_root, "native");
    private static string Workspace(string root) =>
        Path.Combine(root, "workspaces", Convert.ToHexStringLower(SHA256.HashData("main"u8)));
    private static WorkspaceCheckpoints Checkpoints(string root) => new(Workspace(root), Path.Combine(root, "checkpoints"), "main");

    public void Dispose() => Directory.Delete(_root, true);

    private PawStore Open()
    {
        var store = new PawStore(Source);
        store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "https://offline.invalid", "fake", "MODEL_KEY"));
        store.SaveAgent(new("main", "Writer", "Help", "p"));
        return store;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestrictedProfilesRequireExplicitDocumentAccessAndNeverPreservePrivateServices(bool trusted)
    {
        using var store = Open();
        const string persona = """{"files":["CONTEXT.md"],"automatic_memory":true,"onboarding":true,"language":"ru"}""";
        const string privateValue = "private-advisor-fixture";
        store.SetSetting("persona:main", persona);
        store.SetSetting("advisor:main", privateValue);
        store.SetSetting("proactive:v1", privateValue);
        store.SetSetting("decision-model:main", privateValue);
        store.SetSetting("api_key", privateValue);
        var documents = new WorkspaceService(Workspace(Source));
        await documents.WriteTextAsync("CONTEXT.md", "Persona material", Token);
        Directory.CreateDirectory(Path.Combine(Source, "advisor"));
        await File.WriteAllTextAsync(Path.Combine(Source, "advisor", "sample.md"), privateValue, Token);
        var checkpoints = Checkpoints(Source);
        await checkpoints.SetOptionsAsync(new CheckpointOptions(Automatic: true), Token);
        await checkpoints.SnapshotAsync("saved", Token);

        var backup = ProfileArchive.Export(Source, Archive, Token);
        Assert.Contains("advisor", backup.Excluded);
        Assert.Contains(backup.Excluded, item => item.EndsWith(".native-checkpoints-v1.json", StringComparison.Ordinal));
        using (var zip = ZipFile.OpenRead(Archive))
        {
            foreach (var entry in zip.Entries)
            {
                using var input = new StreamReader(entry.Open(), Encoding.UTF8);
                Assert.DoesNotContain(privateValue, await input.ReadToEndAsync(Token));
            }
        }
        ProfileArchive.Restore(Archive, Target, trusted ? backup.Sha256 : null, Token);
        using var copy = new PawStore(Target);
        using var document = JsonDocument.Parse(copy.Setting("persona:main")!);
        var settings = document.RootElement;
        Assert.Equal("ru", settings.GetProperty("language").GetString());
        Assert.Equal(trusted, settings.GetProperty("automatic_memory").GetBoolean());
        Assert.Equal(trusted, settings.GetProperty("onboarding").GetBoolean());
        Assert.Equal(trusted ? 1 : 0, settings.GetProperty("files").GetArrayLength());
        Assert.Null(copy.Setting("advisor:main"));
        Assert.Null(copy.Setting("proactive:v1"));
        Assert.Null(copy.Setting("decision-model:main"));
        Assert.Null(copy.Setting("api_key"));
        Assert.False(Directory.Exists(Path.Combine(Target, "advisor")));
        Assert.False((await Checkpoints(Target).GetOptionsAsync(Token)).Automatic);
        Assert.True((await checkpoints.GetOptionsAsync(Token)).Automatic);
        Assert.Equal(persona, store.Setting("persona:main"));
    }

    [Fact]
    public void DefaultPersonaFilesAreExplicitlyUnselectedOnAnUntrustedRestore()
    {
        using var store = Open();
        ProfileArchive.Export(Source, Archive, Token);
        ProfileArchive.Restore(Archive, Target, cancellationToken: Token);
        using var copy = new PawStore(Target);
        using var settings = JsonDocument.Parse(copy.Setting("persona:main")!);
        Assert.Equal(0, settings.RootElement.GetProperty("files").GetArrayLength());
        Assert.Null(store.Setting("persona:main"));
    }

    [Fact]
    public void UnknownOrCrossOwnedScopeCannotBePublished()
    {
        using var store = Open();
        Assert.Throws<KeyNotFoundException>(() => ProfileArchive.ExportAgents(Source, Archive, ["missing"], Token));
        Assert.False(File.Exists(Archive));
        var a = ChatSpec.Create("main");
        var b = ChatSpec.Create("main");
        store.SaveChat(a);
        store.SaveChat(b);
        new LoopService(store).CreateGoal(a.Id, "Read notes");
        store.SetSetting("loops:" + b.Id, store.Setting("loops:" + a.Id));
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public async Task ADisguisedRuntimeIsExcludedEvenInsideACheckpoint()
    {
        using var store = Open();
        var documents = new WorkspaceService(Workspace(Source));
        await documents.WriteTextAsync("readme.md", "Keep this document", Token);
        await File.WriteAllBytesAsync(Path.Combine(documents.Root, "helper"),
            [0x7f, (byte)'E', (byte)'L', (byte)'F', 0x02, 0x01], Token);
        await Checkpoints(Source).SnapshotAsync("unsafe", Token);
        var backup = ProfileArchive.Export(Source, Archive, Token);
        Assert.Equal(0, backup.Checkpoints);
        Assert.Contains(backup.Excluded, path => path.EndsWith("/helper", StringComparison.Ordinal));
        ProfileArchive.Restore(Archive, Target, backup.Sha256, Token);
        Assert.False(File.Exists(Path.Combine(Workspace(Target), "helper")));
        Assert.True(File.Exists(Path.Combine(Workspace(Target), "readme.md")));
    }
}
