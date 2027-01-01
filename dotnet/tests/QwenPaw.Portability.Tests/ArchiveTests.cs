using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Checkpoints;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Scheduling;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-archive-").FullName;
    private static readonly string Folder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("agent")));
    private string Source => Path.Combine(_root, "source");
    private string Archive => Path.Combine(_root, "profile.zip");
    private string Target => Path.Combine(_root, "restored");
    private static string Workspace(string root) => Path.Combine(root, "workspaces", Folder);

    [Fact]
    public void ReviewedProfileRestoresTheReasoningPreferenceWithoutChangingTheProvider()
    {
        var token = TestContext.Current.CancellationToken;
        using var source = Create();
        var model = Assert.Single(source.Providers());
        var chat = Assert.Single(source.Chats("agent"));
        var changed = source.SetChatReasoning(chat, model, "high");
        var artifact = ProfileArchive.Export(Source, Archive, token);
        ProfileArchive.Restore(Archive, Target, artifact.Sha256, token);
        using var copy = new PawStore(Target);
        var restored = Assert.Single(copy.Chats("agent"));
        Assert.Equal(changed, restored);
        Assert.Equal("high", ChatReasoning.Resolve(restored, model).ReasoningEffort);
        Assert.Null(Assert.Single(copy.Providers()).ReasoningEffort);
    }

    private PawStore Create()
    {
        var store = new PawStore(Source);
        store.SaveProvider(new ProviderProfile("model", "Test", ProviderKind.OpenAI, "https://model.example/v1",
            "model", "MODEL_TOKEN"));
        store.SaveAgent(new AgentProfile("agent", "Test agent", "Instructions", "model", ShellEnabled: true));
        store.SetSetting("active-agent", "agent");
        store.SetSetting("mcp:agent", """[{"Name":"sample","Endpoint":"/local/application"}]""");
        store.SetSetting("channel:agent:imessage", """{"MessageSender":"/local/imsg"}""");
        store.SetSetting("channel:agent:sip", """{"Speech":{"Executable":"/local/ffmpeg"}}""");
        store.SetSetting("powercontext:agent", """{"BaseUrl":"https://example.org"}""");
        store.SetSetting("remote-memory:agent", """{"BaseUrl":"https://example.net"}""");
        store.SetSetting("remote-memory-error:agent", "error");
        store.SetSetting("acp:agent", """{"executable":"/private/path"}""");
        store.SetSetting("media-tools:agent", Guid.NewGuid().ToString("N"));
        store.SetSetting("delivery:chat", "private-receipt");
        store.SetSetting("memory-revision:agent", Guid.NewGuid().ToString("N"));
        store.VariableScope("agent");
        var chat = ChatSpec.Create("agent", "Test chat");
        store.SaveChat(chat);
        store.Append(chat.Id, new ChatMessage(Role.User, "Read this"));
        store.Append(chat.Id, new ChatMessage(Role.Assistant, "Answer\n⟦topic⟧"));
        return store;
    }

    private static JobScheduler Jobs(string path) => new(Path.Combine(path, "jobs.json"),
        (_, _) => throw new InvalidOperationException("Never execute a scheduled job in a transfer."));

    [Fact]
    public async Task TrustedRoundTripRebindsCheckpointsAndKeepsWorkspaceHistoryAndSchedules()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        using var inbox = new InboxStore(Source);
        inbox.Publish(new InboxMessage("agent", "cron", "a", "completed", "success", "Report", "Done"));
        var files = new WorkspaceService(Workspace(Source));
        files.InitializeAgentFiles();
        await files.WriteTextAsync("docs/report.md", "original", token);
        await files.WriteMemoryAsync("remember me", token);
        files.SaveSkill("custom", "# Custom");
        files.SetSkillEnabled("custom", true);
        var checkpoints = new WorkspaceCheckpoints(files.Root, Path.Combine(Source, "checkpoints"), "agent");
        var old = await checkpoints.SnapshotAsync("saved", token);
        await files.WriteTextAsync("docs/report.md", "revised", token);
        using var scheduler = Jobs(Source);
        scheduler.Upsert(new ScheduledJob("job", JobSchedule.Cron("0 10 * * mon"),
            JsonSerializer.Serialize(new { AgentId = "agent", Title = "Job", Prompt = "prompt" })));
        await File.WriteAllTextAsync(Path.Combine(files.Root, ".env"), "password=private-value", token);
        Directory.CreateDirectory(Path.Combine(Source, "models"));
        await File.WriteAllTextAsync(Path.Combine(Source, "models", "program"), "executable", token);
        Directory.CreateDirectory(Path.Combine(Source, "variables"));
        await File.WriteAllTextAsync(Path.Combine(Source, "variables", "agent.qpv"), "vault", token);

        var snapshot = ProfileArchive.Export(Source, Archive, token);
        Assert.Equal(1, snapshot.Agents);
        Assert.Equal(1, snapshot.Chats);
        Assert.Equal(1, snapshot.Jobs);
        Assert.Equal(1, snapshot.Checkpoints);
        Assert.Contains("models", snapshot.Excluded);
        Assert.Contains(snapshot.Excluded, item => item.EndsWith("/.env", StringComparison.Ordinal));
        var verified = ProfileArchive.Verify(Archive, token);
        Assert.Equal(snapshot.Sha256, verified.Sha256);
        Assert.Equal(snapshot.FileCount, verified.FileCount);
        ProfileArchive.Restore(Archive, Target, snapshot.Sha256, token);
        using var copy = new PawStore(Target);
        using var restoredInbox = new InboxStore(Target);
        Assert.True(Assert.Single(copy.Agents()).ShellEnabled);
        Assert.Equal("MODEL_TOKEN", Assert.Single(copy.Providers()).KeyVariable);
        Assert.Equal(store.Setting("mcp:agent"), copy.Setting("mcp:agent"));
        Assert.Null(copy.Setting("channel:agent:imessage"));
        Assert.Null(copy.Setting("channel:agent:sip"));
        Assert.Null(copy.Setting("powercontext:agent"));
        Assert.Null(copy.Setting("remote-memory:agent"));
        Assert.Null(copy.Setting("remote-memory-error:agent"));
        Assert.Null(copy.Setting("acp:agent"));
        Assert.Null(copy.Setting("media-tools:agent"));
        Assert.Null(copy.Setting("delivery:chat"));
        Assert.Null(copy.Setting("memory-revision:agent"));
        Assert.Null(copy.Setting("variable-scope:agent"));
        Assert.False(Directory.Exists(Path.Combine(Target, "variables")));
        var chat = Assert.Single(copy.Chats("agent"));
        Assert.Equal(store.Rows(chat.Id), copy.Rows(chat.Id));
        Assert.Equal("Done", Assert.Single(restoredInbox.Query("agent").Events).Body);
        var restored = new WorkspaceService(Workspace(Target));
        Assert.Equal("remember me", await restored.ReadMemoryAsync(token));
        Assert.True(restored.ListSkills().Single(skill => skill.Name == "custom").Enabled);
        Assert.False(File.Exists(Path.Combine(restored.Root, ".env")));
        Assert.False(Directory.Exists(Path.Combine(Target, "models")));
        using var jobs = Jobs(Target);
        Assert.True(Assert.Single(jobs.ListJobs()).Job.Enabled);
        var moved = new WorkspaceCheckpoints(restored.Root, Path.Combine(Target, "checkpoints"), "agent");
        var checkpoint = Assert.Single(await moved.ListAsync(token));
        Assert.NotEqual(old.Id, checkpoint.Id);
        var diff = await moved.DiffAsync(checkpoint.Id, cancellationToken: token);
        Assert.Equal("docs/report.md", Assert.Single(diff).Path);
        await moved.RestoreAsync(checkpoint.Id, diff, token);
        Assert.Equal("original", await restored.ReadTextAsync("docs/report.md", token));
        Assert.Equal("revised", await files.ReadTextAsync("docs/report.md", token));
    }

    [Fact]
    public async Task UntrustedRestoreDropsExternalBindingsAndDisablesAutomation()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        var files = new WorkspaceService(Workspace(Source));
        files.SaveSkill("custom", "# Custom");
        files.SetSkillEnabled("custom", true);
        Directory.CreateDirectory(Path.Combine(files.Root, ".qwenpaw"));
        await File.WriteAllTextAsync(Path.Combine(files.Root, ".qwenpaw", "projects.json"), "{}", token);
        using var scheduler = Jobs(Source);
        scheduler.Upsert(new ScheduledJob("job", JobSchedule.Cron("0 10 * * *"),
            JsonSerializer.Serialize(new { AgentId = "agent", Title = "Job", Prompt = "prompt" })));
        ProfileArchive.Export(Source, Archive, token);
        ProfileArchive.Restore(Archive, Target, cancellationToken: token);
        using var copy = new PawStore(Target);
        var agent = Assert.Single(copy.Agents());
        Assert.False(agent.ShellEnabled);
        Assert.False(agent.ToolsEnabled);
        Assert.Equal("qwenpaw-local", Assert.Single(copy.Providers()).Id);
        Assert.Null(copy.Setting("mcp:agent"));
        var restored = new WorkspaceService(Workspace(Target));
        Assert.False(restored.ListSkills().Single(s => s.Name == "custom").Enabled);
        Assert.False(File.Exists(Path.Combine(restored.Root, ".qwenpaw", "projects.json")));
        using var jobs = Jobs(Target);
        Assert.False(Assert.Single(jobs.ListJobs()).Job.Enabled);
        Assert.True(Assert.Single(scheduler.ListJobs()).Job.Enabled);
    }

    [Fact]
    public async Task RestrictedRestoreAcceptsMemoryOnlyWorkspacesWithoutProjectMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        var memory = Directory.CreateDirectory(Path.Combine(Workspace(Source), "memory"));
        await File.WriteAllTextAsync(Path.Combine(memory.FullName, "note.md"), "A note", token);
        ProfileArchive.Export(Source, Archive, token);
        ProfileArchive.Restore(Archive, Target, cancellationToken: token);
        Assert.Equal("A note", await File.ReadAllTextAsync(Path.Combine(Workspace(Target), "memory", "note.md"), token));
    }

    [Fact]
    public void RestoreRequiresAFreshTargetAndAnExactTrustedDigest()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        ProfileArchive.Export(Source, Archive, token);
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Restore(Archive, Target, new string('0', 64), token));
        Assert.False(Directory.Exists(Target));
        Assert.Throws<IOException>(() => ProfileArchive.Export(Source, Archive, token));
        Assert.Throws<IOException>(() => ProfileArchive.Restore(Archive, Source, cancellationToken: token));
        Assert.Throws<IOException>(() => ProfileArchive.Export(Source, Path.Combine(Source, "nested.zip"), token));
        Assert.Equal(2, store.History(Assert.Single(store.Chats("agent")).Id).Count);
    }

    [Theory]
    [InlineData("data/../../escaped")]
    [InlineData("data/qwenpaw.db")]
    [InlineData("data/QWENPAW.db")]
    [InlineData("data/inbox.db")]
    [InlineData("manifest.json")]
    public void ExtraDuplicateAndEscapingEntriesAbortBeforePublication(string name)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        ProfileArchive.Export(Source, Archive, token);
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
            zip.CreateEntry(name);
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Restore(Archive, Target, cancellationToken: token));
        Assert.False(Directory.Exists(Target));
        Assert.False(File.Exists(Path.Combine(_root, "escaped")));
    }

    [Fact]
    public void TamperingAndSymbolicLinksFailVerification()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = Create();
        ProfileArchive.Export(Source, Archive, token);
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
        {
            using var stream = zip.GetEntry("data/qwenpaw.db")!.Open();
            stream.WriteByte(0);
        }
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Verify(Archive, token));
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Workspace(Source));
        File.CreateSymbolicLink(Path.Combine(Workspace(Source), "public.md"), Archive);
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Path.Combine(_root, "second.zip"), token));
        Assert.False(File.Exists(Path.Combine(_root, "second.zip")));
    }

    [Fact]
    public void ActiveRunsAndCancellationNeverLeaveAnArchiveBehind()
    {
        using var store = Create();
        var chat = Assert.Single(store.Chats("agent"));
        store.SaveRun(new RunInfo("busy", chat.Id, "model", "model", RunState.Running, DateTimeOffset.UtcNow));
        Assert.Throws<InvalidOperationException>(() => ProfileArchive.Export(Source, Archive, TestContext.Current.CancellationToken));
        Assert.Throws<OperationCanceledException>(() => ProfileArchive.Export(Source, Archive, new CancellationToken(true)));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void AClosedProfileKeepsItsOriginalDatabaseBytesAndAcquiresNoNewSidecars()
    {
        var token = TestContext.Current.CancellationToken;
        using (Create()) { }
        using (var inbox = new InboxStore(Source))
            inbox.Publish(new InboxMessage("agent", "mail", "message", "incoming", "ok", "Received", "News"));
        string[] Fingerprints() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => path + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        var original = Fingerprints();
        ProfileArchive.Export(Source, Archive, token);
        Assert.Equal(original, Fingerprints());
        ProfileArchive.Restore(Archive, Target, cancellationToken: token);
        using var restored = new InboxStore(Target);
        Assert.Equal("News", Assert.Single(restored.Query("agent").Events).Body);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
