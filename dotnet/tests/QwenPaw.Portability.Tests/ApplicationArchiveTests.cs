using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Creator;
using QwenPaw.Data;
using QwenPaw.Inbox;
using QwenPaw.Kanban;
using QwenPaw.Loops;
using QwenPaw.Scheduling;
using QwenPaw.Storage;
using QwenPaw.Workspace;
using Xunit;

namespace QwenPaw.Portability.Tests;

public sealed class ApplicationArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-app-archive-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Combine(_root, "source");
    private string Archive => Path.Combine(_root, "backup.zip");
    private string Target => Path.Combine(_root, "restored");
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Area(string root, string name, string agent) => Path.Combine(root, name, Hash(agent));
    private static CreatorService Creator(string root, string agent) =>
        new(Area(root, "creator", agent), new WorkspaceService(Area(root, "workspaces", agent)));

    private static readonly JsonSerializerOptions Settings = new() { Converters = { new JsonStringEnumConverter() } };
    private const string Board = "kanban:board:v1";

    private PawStore Open()
    {
        var store = new PawStore(Source);
        store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "https://offline.invalid", "fake", "MODEL_KEY"));
        store.SaveAgent(new("main", "Writer", "Help", "p", ShellEnabled: true));
        store.SetSetting("active-agent", "main");
        return store;
    }

    private async Task<(ChatSpec Chat, CreatorProject Project, DataResult Result)> Populate(PawStore store, string agent)
    {
        var chat = ChatSpec.Create(agent);
        store.SaveChat(chat);
        var creator = Creator(Source, agent);
        var project = await creator.CreateAsync("Diary", "Plan shots", cancellationToken: Token);
        project = await creator.AddAssetAsync(project.Id, "notes.md", "Project material"u8.ToArray(), Token);
        project = await creator.ProposeAsync(project.Id, "Draft", new CreatorEdit(Script: "New draft"),
            project.Version, Token);
        store.SetSetting($"creator-chat:{agent}:{chat.Id}", project.Id);
        var csv = Path.Combine(_root, agent + ".csv");
        await File.WriteAllTextAsync(csv, "region,value\nWest,3\nEast,5\n", Token);
        var data = new DataWorkspace(Path.Combine(Source, "analysis"), agent);
        var dataset = await data.ImportCsvAsync("sales", csv, cancellationToken: Token);
        var result = await data.QueryAsync("sales", $"SELECT * FROM \"{dataset.Tables[0].Name}\"", cancellationToken: Token);
        store.SetSetting("data-chat:" + chat.Id, JsonSerializer.Serialize(new { sales = dataset.Revision }));
        new LoopService(store).CreateGoal(chat.Id, "Release the report");
        return (chat, project, result);
    }

    private static KanbanCard Card(string? agent, string title)
    {
        var now = DateTimeOffset.UtcNow;
        return new KanbanCard(Guid.NewGuid().ToString("D"), title, "", agent, "en",
            agent == null ? KanbanColumn.Backlog : KanbanColumn.Todo, now, now)
        { Revision = 1 };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectsSnapshotsHistoryAndWorkflowsRoundTripWithExplicitTrust(bool trusted)
    {
        using var store = Open();
        var (chat, original, result) = await Populate(store, "main");
        store.SetSetting(Board, JsonSerializer.Serialize(new[] { Card("main", "Queued") }, Settings));
        var exported = ProfileArchive.Export(Source, Archive, Token);
        var verified = ProfileArchive.Verify(Archive, Token);
        var restored = ProfileArchive.Restore(Archive, Target, trusted ? exported.Sha256 : null, Token);
        foreach (var report in new[] { exported, verified, restored })
        {
            Assert.Equal(1, report.CreatorProjects);
            Assert.Equal(1, report.DataSets);
            Assert.Equal(1, report.AnalysisResults);
            Assert.Equal(1, report.Loops);
            Assert.Equal(1, report.KanbanCards);
        }
        using var copy = new PawStore(Target);
        var creator = Creator(Target, "main");
        var project = await creator.GetAsync(original.Id, Token);
        Assert.Equal(original.History, project.History);
        Assert.Equal(original.Proposals, project.Proposals);
        var review = await creator.GetReviewAsync(project.Id, project.Proposals[0].Id, Token);
        Assert.Equal("New draft", review.After.Script);
        Assert.Equal("", review.Before.Script);
        Assert.Equal("Project material"u8.ToArray(), await creator.ReadAssetAsync(project.Id, project.Assets[0].Id, Token));
        var data = new DataWorkspace(Path.Combine(Target, "analysis"), "main");
        var copyResult = await data.GetResultAsync("sales", result.Id, Token);
        Assert.Equal(result.Trace.Revision, copyResult.Trace.Revision);
        Assert.Equal(2, copyResult.Rows.Length);
        Assert.Single(await data.HistoryAsync("sales", Token));
        var selection = "data-chat:" + chat.Id;
        Assert.Equal(trusted ? store.Setting(selection) : null, copy.Setting(selection));
        Assert.Equal(trusted ? original.Id : null, copy.Setting($"creator-chat:main:{chat.Id}"));
        Assert.Equal(trusted ? LoopPhase.Ready : LoopPhase.Paused, new LoopService(copy).Status(chat.Id)?.Phase);
        var card = Assert.Single(JsonSerializer.Deserialize<KanbanCard[]>(copy.Setting(Board)!, Settings)!);
        Assert.Equal(trusted, card.Error == null);
        Assert.Empty(card.Attempts);
        Assert.Empty(copy.Runs());
        Assert.Equal(LoopPhase.Ready, new LoopService(store).Status(chat.Id)?.Phase);
    }

    [Theory]
    [InlineData("*.bin")]
    [InlineData("tables.qpd")]
    [InlineData("schema.qpd")]
    [InlineData("*.qpr")]
    public async Task ChangedApplicationContentIsRejectedBeforeArchivePublication(string pattern)
    {
        using var store = Open();
        await Populate(store, "main");
        var file = Assert.Single(Directory.EnumerateFiles(Source, pattern, SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(file, Token);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file, bytes, Token);
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public async Task CopiedDataCannotBeAssignedToADifferentAgentByRenamingItsFolder()
    {
        using var store = Open();
        store.SaveAgent(new("other", "Other", "Read", "p"));
        await Populate(store, "main");
        var root = Path.Combine(Source, "analysis");
        Directory.Move(Path.Combine(root, "agent-" + Hash("main")), Path.Combine(root, "agent-" + Hash("other")));
        Assert.Throws<InvalidDataException>(() => ProfileArchive.Export(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public async Task RuntimeFilesCachesAndStoredCredentialsDoNotEnterTheArchive()
    {
        using var store = Open();
        var (chat, _, _) = await Populate(store, "main");
        const string privateValue = "private-fixture-e3d41fa9";
        store.SetSetting("login:main:provider:p", privateValue);
        store.SetSetting("access-token", privateValue);
        store.SetSetting("mcp:main", JsonSerializer.Serialize(new[] { new { Args = new[] { privateValue } } }));
        store.SetSetting("visual-receipt:" + chat.Id, privateValue);
        string[] paths =
        [
            Path.Combine(Area(Source, "workspaces", "main"), "bin", "runtime"),
            Path.Combine(Area(Source, "workspaces", "main"), "client.dll"),
            Path.Combine(Area(Source, "creator", "main"), "ffmpeg"),
            Path.Combine(Source, "analysis", "agent-" + Hash("main"), "cache", "display.qpd"),
            Path.Combine(Source, "credentials", "token")
        ];
        foreach (var path in paths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, privateValue, Token);
        }
        var exported = ProfileArchive.Export(Source, Archive, Token);
        Assert.Contains("credentials", exported.Excluded);
        Assert.Contains("private or stale settings", exported.Excluded);
        await AssertNoContent(privateValue);
        ProfileArchive.Restore(Archive, Target, exported.Sha256, Token);
        using var copy = new PawStore(Target);
        Assert.Null(copy.Setting("mcp:main"));
        Assert.Null(copy.Setting("login:main:provider:p"));
        Assert.Equal(privateValue, store.Setting("login:main:provider:p"));
    }

    [Fact]
    public async Task SelectedAgentArchiveExcludesOtherProfilesAndCrossAgentJournals()
    {
        using var store = Open();
        const string other = "other-private-fixture-73d2";
        store.SaveProvider(new("unused", "Separate", ProviderKind.OpenAI, "https://offline.invalid", "unused"));
        store.SaveAgent(new("other", "Other", other, "unused"));
        store.SetSetting("active-agent", "other");
        store.SetSetting("unknown-setting", other);
        var selected = await Populate(store, "main");
        var removed = await Populate(store, "other");
        store.Append(removed.Chat.Id, new ChatMessage(Role.User, other));
        store.SetSetting(Board, JsonSerializer.Serialize(new[] { Card("main", "Work"), Card("other", other), Card(null, other) }, Settings));
        using var inbox = new InboxStore(Source);
        inbox.Publish(new InboxMessage("main", "task", "notice", "failed", "error", "Cross-agent", other));
        using var scheduler = new JobScheduler(Path.Combine(Source, "jobs.json"),
            (_, _) => throw new InvalidOperationException("Never dispatch from a transfer."));
        foreach (var id in new[] { "main", "other" })
            scheduler.Upsert(new ScheduledJob(id, JobSchedule.Cron("0 10 * * mon"),
                JsonSerializer.Serialize(new { AgentId = id, Prompt = id == "main" ? "Selected" : other })));

        var report = ProfileArchive.ExportAgents(Source, Archive, ["main"], Token);
        Assert.Equal(1, report.Agents);
        Assert.Equal(1, report.Chats);
        Assert.Equal(1, report.Loops);
        Assert.Equal(1, report.CreatorProjects);
        Assert.Equal(1, report.DataSets);
        Assert.Equal(1, report.AnalysisResults);
        Assert.Equal(1, report.KanbanCards);
        Assert.Equal(1, report.Jobs);
        await AssertNoContent(other);
        ProfileArchive.Restore(Archive, Target, report.Sha256, Token);
        using var copy = new PawStore(Target);
        Assert.Equal("main", Assert.Single(copy.Agents()).Id);
        Assert.Equal("main", copy.Setting("active-agent"));
        Assert.Equal("p", Assert.Single(copy.Providers()).Id);
        Assert.NotNull(copy.GetChat(selected.Chat.Id));
        Assert.Null(copy.GetChat(removed.Chat.Id));
        Assert.False(File.Exists(Path.Combine(Target, "inbox.db")));
        Assert.False(Directory.Exists(Area(Target, "creator", "other")));
        Assert.False(Directory.Exists(Path.Combine(Target, "analysis", "agent-" + Hash("other"))));
        Assert.Equal(2, store.Agents().Count);
        Assert.Equal(2, scheduler.ListJobs().Count);
    }

    private async Task AssertNoContent(string value)
    {
        using var archive = ZipFile.OpenRead(Archive);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Token);
            Assert.DoesNotContain(value, Encoding.UTF8.GetString(bytes.ToArray()), StringComparison.Ordinal);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
