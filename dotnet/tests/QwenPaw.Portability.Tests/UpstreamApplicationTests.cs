using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Creator;
using QwenPaw.Kanban;
using QwenPaw.Loops;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed class UpstreamApplicationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-app-migrate-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Combine(_root, "python");
    private string Target => Path.Combine(_root, "native");
    private const string Mission = "workspaces/main/.qwenpaw/missions/mission-2026-01-05/";
    private const string Board = "plugins/agent-kanban/data/issues.json";
    private const string Project = "creator-runtime/story-1/project.json";
    private const string Brief = """
        {"schema_version":12,"project_id":"story-1","name":"Rain","description":"An early storm",
         "scenario":"short_drama","settings":{"key":"opaque-private-fixture"}}
        """;

    public void Dispose() => Directory.Delete(_root, true);

    private void Put(string name, string content)
    {
        var path = Path.Combine(Source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Profile()
    {
        Put("workspaces/main/agent.json", """{"id":"main"}""");
        Put(Board, """
            [{"id":"90000000-abcd-4123-beef-000000000001","title":"Review","status":"in_progress",
              "assignee":"main","run":"opaque-private-fixture","language":"en"},
             {"id":"90000000-abcd-4123-beef-000000000002","title":"Polish","status":"todo","assignee":"absent"},
             {"id":"90000000-abcd-4123-beef-000000000003","title":"private","description":"password=opaque-private-fixture"}]
            """);
        Put(Mission + "task.md", "Review the story");
        Put(Mission + "loop_config.json", """
            {"session_id":"ignored","max_iterations":4,"max_retries_per_story":1,
             "verification_instructions":"Check the final scene","verify_commands":["opaque-private-fixture"],
             "repo_root":"/some/external/directory"}
            """);
        Put(Mission + "prd.json", """
            {"project":"Story","branchName":"old-repo","userStories":[
             {"id":"US-001","title":"Final scene","acceptanceCriteria":["Sun appears"],"priority":1,
              "passes":true,"notes":"opaque-private-fixture"}]}
            """);
        Put(Project, Brief);
        Put("creator-runtime/model_config.json", """{"api_key":"opaque-private-fixture"}""");
        Put("creator-runtime/story-1/assets/private.md", "opaque-private-fixture");
        Put("apps/qwenpaw-data/config.json", """{"api_key":"opaque-private-fixture"}""");
    }

    [Fact]
    public async Task ImportsOnlyReviewedSpecificationsWithNewOwnersAndNoPreviousAuthority()
    {
        Profile();
        var plan = UpstreamMigration.Preview(Source, Token);
        Assert.Equal(2, plan.KanbanCards);
        Assert.Equal(1, plan.Missions);
        Assert.Equal(1, plan.CreatorProjects);
        var agent = Assert.Single(plan.Agents);
        Assert.Equal(1, agent.Chats);
        Assert.Equal(0, agent.Documents);
        Assert.Contains(".qwenpaw/missions/mission-2026-01-05/prd.json", agent.Files);
        Assert.False(Directory.Exists(Target));

        var report = UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token);
        Assert.Equal(plan.KanbanCards, report.KanbanCards);
        Assert.Equal(plan.Missions, report.Missions);
        Assert.Equal(plan.CreatorProjects, report.CreatorProjects);
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("main"));
        Assert.Equal("mission-import", chat.Source);
        var loop = Assert.Single(new LoopService(store).List(chat.Id));
        Assert.Equal(LoopPhase.AwaitingConfirmation, loop.Phase);
        Assert.Equal("Review the story", loop.Objective);
        Assert.Equal("Check the final scene", loop.VerificationInstructions);
        Assert.Equal(4, loop.Budget.MaxIterations);
        Assert.Equal(1, loop.Budget.MaxRetriesPerStory);
        var story = Assert.Single(loop.Stories);
        Assert.False(story.Passed);
        Assert.Null(story.Feedback);
        Assert.Empty(store.Runs());

        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var cards = JsonSerializer.Deserialize<KanbanCard[]>(store.Setting("kanban:board:v1")!, options)!;
        Assert.Equal(2, cards.Length);
        Assert.Equal("main", cards[0].Assignee);
        Assert.Equal(KanbanColumn.Todo, cards[0].Column);
        Assert.NotNull(cards[0].Error);
        Assert.Empty(cards[0].Attempts);
        Assert.Null(cards[1].Assignee);
        Assert.Equal(KanbanColumn.Backlog, cards[1].Column);

        var owner = Convert.ToHexStringLower(SHA256.HashData("main"u8));
        var creator = new CreatorService(Path.Combine(Target, "creator", owner),
            new WorkspaceService(Path.Combine(Target, "workspaces", owner)));
        var project = Assert.Single(await creator.ListAsync(Token));
        Assert.Equal("Rain", project.Name);
        Assert.Equal(CreatorMode.ShortDrama, project.Mode);
        Assert.Equal(0, project.AssetCount);
        Assert.Equal("An early storm", (await creator.GetAsync(project.Id, Token)).Content.Goal);
        Assert.Equal(Brief, await File.ReadAllTextAsync(Path.Combine(Source, Project), Token));
        foreach (var file in Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories))
        {
            using var source = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            Assert.DoesNotContain("opaque-private-fixture", await reader.ReadToEndAsync(Token));
        }
        var archive = ProfileArchive.Export(Target, Path.Combine(_root, "migrated.zip"), Token);
        Assert.Equal((1, 2, 1), (archive.Loops, archive.KanbanCards, archive.CreatorProjects));
    }

    [Theory]
    [InlineData(Board)]
    [InlineData(Mission + "task.md")]
    [InlineData(Mission + "prd.json")]
    [InlineData(Mission + "loop_config.json")]
    [InlineData(Project)]
    public void ApplicationChangesInvalidateTheReviewedPlan(string file)
    {
        Profile();
        var plan = UpstreamMigration.Preview(Source, Token);
        Put(file, "changed");
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void AmbiguousGlobalCreatorProjectsRemainInTheSourceProfile()
    {
        Profile();
        Put("workspaces/second/MEMORY.md", "# More");
        var plan = UpstreamMigration.Preview(Source, Token);
        Assert.Equal(0, plan.CreatorProjects);
        Assert.Contains(plan.Warnings, warning => warning.Contains("no agent owner"));
        UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token);
        Assert.False(Directory.Exists(Path.Combine(Target, "creator")));
    }

    [Fact]
    public void ExternalPluginSymlinkIsRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        Put("workspaces/main/MEMORY.md", "# Memory");
        Directory.CreateDirectory(Path.Combine(Source, "plugins"));
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(Source, "plugins", "agent-kanban"), outside);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, Token));
    }
}
