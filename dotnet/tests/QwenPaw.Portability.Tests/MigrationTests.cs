using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Scheduling;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-migrate-").FullName;
    private string Source => Path.Combine(_root, "python");
    private string Destination => Path.Combine(_root, "native");

    private void Put(string name, string content)
    {
        var path = Path.Combine(Source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Profile()
    {
        Put("config.json", """
            {
              "agents": {
                "active_agent": "writer",
                "profiles": {
                  "default": {"id":"default","workspace_dir":"workspaces/default"},
                  "writer": {"id":"writer","workspace_dir":"/old/computer/workspaces/writer"}
                }
              },
              "provider_key":"private-value-should-not-migrate"
            }
            """);
        Put(".env", "TOKEN=private-value-should-not-migrate");
        Put("workspaces/default/agent.json", """{"id":"default","name":"Default"}""");
        Put("workspaces/writer/agent.json", """
            {"id":"writer","name":"Writer","description":"Draft documents",
             "backend":"external","mcp":{"command":"untrusted"},
             "channels":{"bot_token":"private-value-should-not-migrate"}}
            """);
        Put("workspaces/writer/AGENTS.md", "# Writer");
        Put("workspaces/writer/MEMORY.md", "Remember 猫");
        Put("workspaces/writer/memory/2026-07-14.md", "A daily note");
        Put("workspaces/writer/digest/wiki/cats.md", "Cats are mammals");
        Put("workspaces/writer/memory/private.md", "api_key=private-value-should-not-migrate");
        Put("workspaces/writer/skills/outline/SKILL.md", "---\nname: outline\n---\n# Outline");
        Put("workspaces/writer/skills/outline/scripts/execute.py", "raise RuntimeError('untrusted')");
        Put("workspaces/writer/skill.json", """{"skills":{"outline":{"enabled":true}}}""");
        Put("workspaces/writer/chats.json", """
            {"version":1,"chats":[{"id":"chat","session_id":"abc","name":"Past work"}]}
            """);
        Put("workspaces/writer/jobs.json", """
            {"version":2,"jobs":[
                {"id":"morning","name":"Prompt","task_type":"agent","enabled":true,
                 "schedule":{"type":"cron","cron":"9 * * mon","timezone":"UTC"},
                 "request":{"input":[{"role":"user","content":[{"type":"text","text":"Draft the morning notes"}]}]},
                 "runtime":{"timeout_seconds":45,"misfire_grace_seconds":78}},
                {"id":"repeat","name":"Reminder","task_type":"text","text":"Review charts",
                 "schedule":{"type":"once","run_at":"2038-10-12T10:00:00","timezone":"UTC",
                             "repeat_every_days":3,"repeat_count":4,"repeat_end_type":"count"}},
                {"id":"bad","task_type":"agent","schedule":{"type":"cron","cron":"invalid"}}
            ]}
            """);
        using var db = new SqliteConnection($"Data Source={Path.Combine(Source, "workspaces/writer/history.db")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE conversation_history(
                seq INTEGER PRIMARY KEY, session_id TEXT, kind TEXT, role TEXT, content TEXT, created_at TEXT);
            INSERT INTO conversation_history VALUES
                (1, 'abc', 'context_msg', 'user', 'Hello', '2022-10-12T10:00:00Z'),
                (2, 'abc', 'model_turn', 'assistant', 'Hello back ⟦topic⟧', '2022-10-12T10:01:00Z');
            """;
        command.ExecuteNonQuery();
    }

    private string[] SourceHashes() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(p => p + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Fact]
    public async Task ReviewsAndMigratesAllRecognizedComponentsWithoutImportingCredentialsOrRunningCode()
    {
        var token = TestContext.Current.CancellationToken;
        Profile();
        var original = SourceHashes();
        var plan = UpstreamMigration.Preview(Source, token);
        Assert.Equal(2, plan.Agents.Count);
        Assert.Equal(64, plan.Fingerprint.Length);
        Assert.Equal(plan.Fingerprint, UpstreamMigration.Preview(Source, token).Fingerprint);
        Assert.False(Directory.Exists(Destination));
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(plan));
        var writer = plan.Agents.Single(a => a.Id == "writer");
        Assert.Equal(4, writer.Documents);
        Assert.Equal(1, writer.Skills);
        Assert.Equal(2, writer.Jobs);
        Assert.Equal(1, writer.Chats);
        Assert.Equal(2, writer.Messages);
        Assert.Contains("digest/wiki/cats.md", writer.Files);
        Assert.DoesNotContain("memory/private.md", writer.Files);
        Assert.Contains(plan.Warnings, warning => warning.Contains("job 3"));

        var result = UpstreamMigration.Apply(Source, Destination, plan.Fingerprint, token);
        Assert.Equal(2, result.Agents);
        Assert.Equal(2, result.Messages);
        Assert.Equal(original, SourceHashes());
        using var store = new PawStore(Destination);
        Assert.Equal("writer", store.Setting("active-agent"));
        Assert.Null(store.Setting("mcp:writer"));
        Assert.Equal("qwenpaw-local", Assert.Single(store.Providers()).Id);
        Assert.All(store.Agents(), agent => Assert.False(agent.ToolsEnabled || agent.ShellEnabled));
        var chat = Assert.Single(store.Chats("writer"));
        Assert.Equal("Hello back ⟦topic⟧", store.History(chat.Id).Last().Text);
        var folder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("writer")));
        var workspace = new WorkspaceService(Path.Combine(Destination, "workspaces", folder));
        Assert.Equal("Remember 猫", await workspace.ReadMemoryAsync(token));
        Assert.Equal("A daily note", await workspace.ReadTextAsync("memory/2026-07-14.md", token));
        Assert.False(workspace.ListSkills().Single(skill => skill.Name == "outline").Enabled);
        Assert.False(Directory.Exists(Path.Combine(workspace.Root, "skills", "outline", "scripts")));
        Assert.False(File.Exists(Path.Combine(workspace.Root, "memory", "private.md")));
        Assert.False(File.Exists(Path.Combine(Destination, ".env")));
        using var scheduler = new JobScheduler(Path.Combine(Destination, "jobs.json"),
            (_, _) => throw new InvalidOperationException("No imported jobs should execute."));
        var jobs = scheduler.ListJobs().Select(item => item.Job).ToArray();
        Assert.Equal(2, jobs.Length);
        Assert.All(jobs, job => Assert.False(job.Enabled));
        var cron = jobs.Single(job => job.Schedule.Expression is not null);
        Assert.Equal(45, cron.TimeoutSeconds);
        Assert.Equal(78, cron.MisfireGraceSeconds);
        Assert.Contains("Draft the morning notes", cron.Payload);
        Assert.Equal(4, jobs.Single(job => job.Schedule.RunAt is not null).Schedule.RepeatCount);
    }

    [Fact]
    public void ChangesAfterReviewAndExistingTargetsCannotOverwriteAProfile()
    {
        var token = TestContext.Current.CancellationToken;
        Profile();
        var review = UpstreamMigration.Preview(Source, token);
        Put("workspaces/writer/skills/outline/SKILL.md", "Different instructions");
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Destination, review.Fingerprint, token));
        Assert.False(Directory.Exists(Destination));
        Assert.Empty(Directory.EnumerateDirectories(_root, ".qwenpaw-transfer-*"));
        var next = UpstreamMigration.Preview(Source, token);
        Assert.NotEqual(review.Fingerprint, next.Fingerprint);
        Directory.CreateDirectory(Destination);
        Assert.Throws<IOException>(() => UpstreamMigration.Apply(Source, Destination, next.Fingerprint, token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Destination));
        Assert.Throws<IOException>(() => UpstreamMigration.Apply(Source, Path.Combine(Source, "nested"), next.Fingerprint, token));
    }

    [Fact]
    public void ExternalWorkspaceReferencesAreIgnoredAndLinkedPathsAreRejected()
    {
        var token = TestContext.Current.CancellationToken;
        var external = Path.Combine(_root, "outside");
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "MEMORY.md"), "outside-data");
        Put("config.json", JsonSerializer.Serialize(new
        {
            agents = new { profiles = new { outside = new { id = "outside", workspace_dir = external } } }
        }));
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, token));
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(Source, "workspaces"));
        Directory.CreateSymbolicLink(Path.Combine(Source, "workspaces", "outside"), external);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, token));
    }

    [Fact]
    public void AStandaloneWorkspaceAndLegacySkillFolderStayReadOnly()
    {
        var token = TestContext.Current.CancellationToken;
        Put("agent.json", """{"id":"standalone","name":"Standalone"}""");
        Put("skill/local/SKILL.md", "# Local skill");
        Put("memory/journal.md", "Entry");
        var before = SourceHashes();
        var plan = UpstreamMigration.Preview(Source, token);
        Assert.Equal("standalone", Assert.Single(plan.Agents).Id);
        var report = UpstreamMigration.Apply(Source, Destination, plan.Fingerprint, token);
        Assert.Equal(1, report.Skills);
        Assert.Equal(1, report.Documents);
        Assert.Equal(before, SourceHashes());
        Assert.False(Directory.Exists(Path.Combine(Source, "skills")));
    }

    [Fact]
    public void PerAgentChatIdCollisionsKeepBothHistoriesAndRebindOnlyLocalParentLinks()
    {
        var token = TestContext.Current.CancellationToken;
        Put("workspaces/a/chats.json", """
            {"chats":[{"id":"shared","session_id":"one","name":"First agent"}]}
            """);
        Put("workspaces/b/chats.json", """
            {"chats":[{"id":"shared","session_id":"one","name":"Second agent"},
                      {"id":"child","session_id":"two","parent_chat_id":"shared","name":"Child"}]}
            """);
        var before = SourceHashes();
        var plan = UpstreamMigration.Preview(Source, token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Remapped"));
        UpstreamMigration.Apply(Source, Destination, plan.Fingerprint, token);
        using var store = new PawStore(Destination);
        Assert.Equal("shared", Assert.Single(store.Chats("a")).Id);
        var second = store.Chats("b").Single(chat => chat.SessionId == "one");
        Assert.NotEqual("shared", second.Id);
        Assert.Equal("shared", second.StorageId);
        Assert.Equal(second.Id, store.GetChat("child")!.ParentChatId);
        Assert.Equal(before, SourceHashes());
    }

    [Fact]
    public void ImportedHeartbeatIsPausedUntilTheNewOwnerReviewsIt()
    {
        var token = TestContext.Current.CancellationToken;
        Put("agent.json", """
            {"id":"solo","heartbeat":{"every":"2h30m","target":"last","enabled":true,
             "timeoutSeconds":45,"activeHours":{"start":"20:00","end":"08:00"}}}
            """);
        Put("HEARTBEAT.md", "Example checklist");
        var review = UpstreamMigration.Preview(Source, token);
        Assert.Equal(1, Assert.Single(review.Agents).Jobs);
        UpstreamMigration.Apply(Source, Destination, review.Fingerprint, token);
        using var scheduler = new JobScheduler(Path.Combine(Destination, "jobs.json"), (_, _) => Task.CompletedTask);
        var info = Assert.Single(scheduler.ListJobs());
        Assert.False(info.Job.Enabled);
        Assert.Equal(HeartbeatRule.JobId("solo"), info.Job.Id);
        Assert.Equal(9000, info.Job.Schedule.RepeatEverySeconds);
        Assert.Equal(45, info.Job.TimeoutSeconds);
        Assert.Null(info.NextRunAt);
    }

    [Fact]
    public void LegacySessionIsBoundToTheReviewedCopy()
    {
        var token = TestContext.Current.CancellationToken;
        Put("agent.json", """{"id":"solo","name":"Solo"}""");
        Put("chats.json", """{"chats":[{"session_id":"one","user_id":"me","channel":"console"}]}""");
        Put("sessions/console/me_one.json", """{"state":{"context":[{"role":"user","content":"before"}]}}""");
        var plan = UpstreamMigration.Preview(Source, token);
        Assert.Equal(1, Assert.Single(plan.Agents).Messages);
        Put("sessions/console/me_one.json", """{"state":{"context":[{"role":"user","content":"changed"}]}}""");
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Destination, plan.Fingerprint, token));
        var before = SourceHashes();
        var current = UpstreamMigration.Preview(Source, token);
        UpstreamMigration.Apply(Source, Destination, current.Fingerprint, token);
        using var store = new PawStore(Destination);
        var chat = Assert.Single(store.Chats("solo"));
        Assert.Equal("changed", Assert.Single(store.History(chat.Id)).Text);
        Assert.Equal(before, SourceHashes());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
