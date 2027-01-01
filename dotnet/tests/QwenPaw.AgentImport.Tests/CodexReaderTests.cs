using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.AgentImport.Tests;

public sealed class CodexReaderTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("paw-codex-fixture-");

    private string Write(string relative, string body)
    {
        string path = Path.Combine(_home.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
        return path;
    }

    private ImportScan Read()
    {
        var scan = new ImportScan(new(ImportProvider.Codex, _home.FullName), TestContext.Current.CancellationToken);
        CodexReader.Read(scan);
        return scan;
    }

    private static string Rollout(string id, string source = "") =>
        $$$"""
        {"type":"session_meta","payload":{"id":"{{{id}}}"{{{source}}}}}
        {"type":"event_msg","payload":{"type":"user_message","message":"automation or internal"}}
        """;

    [Fact]
    public void StitchesCopiesByThreadAndReadsOnlyVisibleDialogue()
    {
        const string first = """
            {"type":"session_meta","payload":{"id":"one","timestamp":"2026-03-01T10:00:00Z"}}
            {"timestamp":"2026-03-01T10:00:01Z","type":"event_msg","payload":{"type":"user_message","message":"First"}}
            {"timestamp":"2026-03-01T10:00:02Z","type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","id":"a","content":[{"type":"Text","text":"Hello"},"world"]}}}
            {"type":"response_item","payload":{"type":"custom_tool_call","call_id":"c","input":"omitted"}}
            {"type":"response_item","payload":{"type":"custom_tool_call_output","call_id":"c","output":"omitted"}}
            """;
        Write("sessions/2026/03/01/rollout-one.jsonl", first);
        Write("sessions/2026/03/02/rollout-copy.jsonl", first + "\n" + """
            {"type":"response_item","payload":{"type":"message","role":"user","content":[{"text":"omitted"}]}}
            {"type":"event_msg","payload":{"type":"agent_reasoning","text":"omitted"}}
            {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","id":"a","text":"omitted"}}}
            {"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","id":"a","content":[{"text":"Next"}]}}}
            {"timestamp":"2026-03-02T10:00:00Z","type":"event_msg","payload":{"type":"agent_message","text":"Last"}}
            """);
        Write("session_index.jsonl", """
            {"id":"one","thread_name":"Old title"}
            broken
            {"id":"one","thread_name":" New title "}
            {"id":"one","thread_name":"  "}
            """);
        var chat = Assert.Single(Read().Conversations);
        Assert.Equal("one", chat.SourceId);
        Assert.Equal("New title", chat.Title);
        Assert.False(chat.Archived);
        Assert.Equal(2, chat.OmittedTools);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), chat.Created);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 10, 0, 0, TimeSpan.Zero), chat.Updated);
        Assert.Equal(new[] { "First", "Hello\nworld", "Next", "Last" }, chat.Messages.Select(m => m.Text));
        Assert.Equal(new[] { Role.User, Role.Assistant, Role.User, Role.Assistant }, chat.Messages.Select(m => m.Role));
        Assert.Equal(chat.Created!.Value.AddSeconds(1), chat.Messages[0].At);
        Assert.DoesNotContain("omitted", JsonSerializer.Serialize(chat));
    }

    [Fact]
    public void ExcludesChildInternalAndAutomatedThreadsStructurallyAcrossCopies()
    {
        Write("sessions/visible.jsonl", Rollout("visible", ",\"source\":\"vscode\",\"thread_source\":\"user\""));
        Write("sessions/copy.jsonl", Rollout("worker"));
        Write("archived_sessions/worker.jsonl", Rollout("worker", ",\"source\":{\"SubAgent\":{\"thread_spawn\":{}}}"));
        Write("sessions/child.jsonl", Rollout("child", ",\"source\":\"SubAgentSpawn\""));
        Write("sessions/guardian.jsonl", Rollout("guardian", ",\"source\":{\"internal\":\"guardian\"}"));
        Write("sessions/consolidation.jsonl", Rollout("memory", ",\"threadSource\":\"MemoryConsolidation\""));
        Write("sessions/automatic.jsonl", Rollout("automatic", ",\"thread_source\":{\"other\":\"automation\"}"));
        Write("sessions/no-events.jsonl", """
            {"type":"session_meta","payload":{"id":"other"}}
            {"type":"response_item","payload":{"type":"message","role":"assistant","content":"ignored"}}
            """);
        var chat = Assert.Single(Read().Conversations);
        Assert.Equal("visible", chat.SourceId);
        Assert.Equal("automation or internal", chat.Title);
    }

    [Fact]
    public void RecoversUuidFromFileAndRetainsArchiveProvenance()
    {
        const string id = "11b0a000-0000-7000-8000-000000000001";
        Write($"archived_sessions/rollout-2026-04-04-{id}.jsonl", """
            {"type":"event_msg","payload":{"type":"agent_message","message":"Archived answer"}}
            """);
        Write("archived_sessions/archive.jsonl", Rollout("both"));
        Write("sessions/active.jsonl", Rollout("both"));
        var scan = Read();
        var archived = Assert.Single(scan.Conversations, chat => chat.Archived);
        Assert.Equal(id, archived.SourceId);
        Assert.Equal("Codex 11b0a000", archived.Title);
        Assert.Equal("both", Assert.Single(scan.Conversations, chat => !chat.Archived).SourceId);
        Assert.Contains(scan.Warnings, x => x.Contains("both active and archived", StringComparison.Ordinal));
    }

    [Fact]
    public void TomlOverridesLiveWalProjectionAndOnlyRunIdsAffectConversationDiscovery()
    {
        Write("sessions/one.jsonl", Rollout("run"));
        Write("sessions/two.jsonl", Rollout("normal"));
        Write("automations/folder/automation.toml", """
            [automation]
            automationId = "daily"
            title = "Daily task"
            instruction = "Review report"
            enabled = true
            [automation.schedule]
            rule = "FREQ=DAILY;BYHOUR=9;BYMINUTE=30"
            timeZone = "UTC"
            """);
        string path = Write("sqlite/codex-dev.db", "");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE automations (ID TEXT, Name TEXT, Prompt TEXT, RRule TEXT, Updated_At INTEGER, Timezone TEXT, extra TEXT);
            INSERT INTO automations VALUES
              ('daily','stale','excluded','FREQ=MINUTELY',9,'UTC','excluded'),
              ('weekly','Weekly','Review my week','FREQ=WEEKLY;BYHOUR=8;BYMINUTE=0;BYDAY=MO,WE,FR',3,'UTC','excluded'),
              ('weekly','old','excluded','FREQ=MINUTELY',1,'UTC','excluded');
            CREATE TABLE automation_runs (thread_id TEXT, archived_user_message TEXT, archived_assistant_message TEXT);
            INSERT INTO automation_runs VALUES ('run','normal','excluded');
            """;
        setup.ExecuteNonQuery();
        var main = File.ReadAllBytes(path);
        var wal = File.ReadAllBytes(path + "-wal");
        var scan = Read();
        Assert.Equal("normal", Assert.Single(scan.Conversations).SourceId);
        Assert.Equal(new[]
        {
            new Draft(ImportKind.Schedule, "daily", "Daily task", "Review report", "30 9 * * *", "UTC"),
            new Draft(ImportKind.Schedule, "weekly", "Weekly", "Review my week", "0 8 * * mon,wed,fri", "UTC")
        }, scan.Drafts);
        Assert.All(scan.Drafts, draft => Assert.False(draft.Enabled));
        Assert.DoesNotContain("excluded", JsonSerializer.Serialize(scan.Drafts));
        Assert.Equal(main, File.ReadAllBytes(path));
        Assert.Equal(wal, File.ReadAllBytes(path + "-wal"));
    }

    [Theory]
    [InlineData("FREQ=MINUTELY", "* * * * *")]
    [InlineData("RRULE:FREQ=HOURLY;BYMINUTE=05,35,5", "5,35 * * * *")]
    [InlineData("FREQ=WEEKLY;BYDAY=SU,TH;BYHOUR=7,14;BYMINUTE=3", "3 7,14 * * sun,thu")]
    [InlineData("FREQ=HOURLY;INTERVAL=2", null)]
    [InlineData("FREQ=DAILY;BYHOUR=24;BYMINUTE=0", null)]
    [InlineData("FREQ=MINUTELY;COUNT=4", null)]
    [InlineData("FREQ=WEEKLY;BYHOUR=1;BYMINUTE=0", null)]
    [InlineData("FREQ=MINUTELY;FREQ=HOURLY", null)]
    [InlineData("DTSTART:20260601T010000Z\\nRRULE:FREQ=MINUTELY", null)]
    public void ConvertsOnlyExactRecurrences(string rule, string? expected)
    {
        Write("automations/candidate/automation.toml", $$"""
            prompt = "Check milestones"
            rrule = "{{rule}}"
            timezone = "UTC"
            """);
        var scan = Read();
        var draft = Assert.Single(scan.Drafts);
        Assert.Equal("candidate", draft.SourceId);
        Assert.Equal(expected, draft.Schedule);
        Assert.False(draft.Enabled);
        Assert.Equal(expected == null, scan.Warnings.Any(x => x.Contains("manual schedule", StringComparison.Ordinal)));
    }

    [Fact]
    public void OneTimeSchedulesSupportTypedDatesAndRejectInvalidTimesAndZones()
    {
        Write("automations/a/automation.toml", """
            task = "Review once"
            run_at = 2027-01-02T04:05:00+02:00
            timezone = "UTC"
            """);
        Write("automations/b/automation.toml", """
            prompt = "Review local"
            [schedule]
            scheduledAt = "2027-01-02T04:05:00"
            tzid = "UTC"
            """);
        Write("automations/c/automation.toml", """
            prompt = "Review timezone"
            rrule = "FREQ=HOURLY"
            timezone = "Invalid/Zone"
            """);
        Write("automations/d/automation.toml", """
            prompt = "Review invalid"
            run_at = "tomorrow"
            timezone = "UTC"
            """);
        var drafts = Read().Drafts;
        Assert.Equal(new string?[] { "2027-01-02T04:05:00.0000000+02:00",
            "2027-01-02T04:05:00.0000000+00:00", null, null }, drafts.Select(x => x.Schedule));
        Assert.All(drafts, draft => Assert.False(draft.Enabled));
    }

    [Fact]
    public void DoesNotLeakMalformedInputsOversizedPromptsOrUnsafeRowValues()
    {
        Write("automations/bad/automation.toml", "prompt = \"sensitive");
        Write("automations/huge/automation.toml", "prompt = \"" + new string('x', 20001) + "\"");
        Write("automations/date/automation.toml", "prompt = 2027-01-02T03:04:05Z");
        Write("sqlite/damaged.db", "sensitive");
        string path = Write("sqlite/tasks.db", "");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = """
                CREATE TABLE automations (id TEXT, prompt TEXT, run_at TEXT, timezone TEXT);
                INSERT INTO automations VALUES
                  ('bad' || char(10), 'sensitive',NULL,NULL),
                  ('blob', zeroblob(100000),NULL,NULL),
                  ('good','Review schedule','2028-02-02T08:30:00Z','UTC');
                """;
            setup.ExecuteNonQuery();
        }
        var scan = Read();
        var draft = Assert.Single(scan.Drafts);
        Assert.Equal("good", draft.SourceId);
        Assert.Equal("2028-02-02T08:30:00.0000000+00:00", draft.Schedule);
        Assert.NotEmpty(scan.Warnings);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(scan.Warnings));
    }

    public void Dispose() => _home.Delete(true);
}
