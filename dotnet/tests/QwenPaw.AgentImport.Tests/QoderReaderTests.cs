using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.AgentImport.Tests;

public sealed class QoderReaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-qoder-");
    private const string Schedules = "ui/globalStorage/aicoding.aicoding-agent/schedule/";
    private const string Ide = "home/projects/project/transcript/";
    private const string Sdk = "home/projects/project/";

    private string PathFor(string relative)
    {
        string path = Path.Combine(_root.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private void Put(string relative, string data) => File.WriteAllText(PathFor(relative), data);

    private ImportScan Scan(bool includeIndex = true)
    {
        var home = Directory.CreateDirectory(Path.Combine(_root.FullName, "home"));
        var data = Directory.CreateDirectory(Path.Combine(_root.FullName, "ui"));
        var scan = new ImportScan(new AgentSource(ImportProvider.Qoder, home.FullName,
            includeIndex ? data.FullName : null), TestContext.Current.CancellationToken);
        QoderReader.Read(scan);
        return scan;
    }

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void IdeWinsOverNewerSdkCopyAndOnlyVisibleMessagesSurvive()
    {
        Put(Ide + "duplicate.jsonl", """
            {"type":"session_meta","data":{"content":{"mode":"agent"}}}
            {"sessionId":"stable","type":"user","timestamp":"1700000000000","message":{"content":" A   question\nhere "}}
            broken
            {"type":"assistant","message":{"role":"assistant","content":[{"type":"thinking","thinking":"private"},{"type":"text","text":"first"},{"type":"tool_use","input":{"x":"private"}},{"type":"text","text":"second"},{"type":"text","hidden":true,"text":"private"}]},"session_id":"stable","timestamp":1700000001}
            {"type":"user","message":{"content":[{"type":"tool_result","content":"private"}]}}
            {"type":"user","message":{"role":"assistant","content":"mismatch"}}
            {"type":"user","isMeta":true,"message":{"content":"private"}}
            {"type":"system","message":{"content":"private"}}
            {"message":{"role":"assistant","content":"final"},"timestamp":"2023-11-14T22:13:22Z"}
            """);
        Put(Sdk + "duplicate.jsonl", """{"type":"user","message":{"content":"other"}}""");
        Put(Sdk + "renamed.jsonl", """{"sessionId":"stable","type":"user","message":{"content":"duplicate"}}""");
        Put(Sdk + "sdk.jsonl", """{"type":"assistant","message":{"content":"SDK"}}""");
        Put(Sdk + "workers/not-visible.jsonl", """{"type":"user","message":{"content":"internal"}}""");

        var scan = Scan(false);
        Assert.Equal(2, scan.Conversations.Count);
        var ide = Assert.Single(scan.Conversations, c => c.SourceId == "stable");
        Assert.Equal("A question here", ide.Title);
        Assert.Equal(2, ide.OmittedTools);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), ide.Created);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000002), ide.Updated);
        Assert.Collection(ide.Messages,
            x => Assert.Equal(new Dialogue(Role.User, " A   question\nhere ", ide.Created), x),
            x => Assert.Equal(new Dialogue(Role.Assistant, "first\nsecond", DateTimeOffset.FromUnixTimeSeconds(1700000001)), x),
            x => Assert.Equal(new Dialogue(Role.Assistant, "final", ide.Updated), x));
        Assert.Equal("SDK", Assert.Single(Assert.Single(scan.Conversations, c => c.SourceId == "sdk").Messages).Text);
        Assert.Contains(scan.Warnings, x => x.Contains("malformed", StringComparison.Ordinal));
    }

    [Fact]
    public void ChildTracesAndConflictingIdentitiesCannotProducePartialRoots()
    {
        const string visible = """{"sessionId":"one","type":"user","message":{"content":"visible"}}""";
        Put(Ide + "parent.jsonl", visible + "\n" + """{"parentSessionId":"another"}""");
        Put(Ide + "child.jsonl", visible + "\n" + """{"type":"session_meta","data":{"content":{"session_type":"worker"}}}""");
        Put(Ide + "conflict.jsonl", visible + "\n" + """{"session_id":"two"}""");
        Put(Ide + "aliases.jsonl", """{"sessionId":"a","session_id":"b","type":"user","message":{"content":"x"}}""");
        Put(Ide + "tools.jsonl", """
            {"type":"assistant","message":{"content":[{"type":"thinking","thinking":"hidden"},{"type":"tool_use","name":"noop"}]}}
            {"type":"user","message":{"content":[{"type":"tool_result","content":"private"}]}}
            """);
        var scan = Scan();
        Assert.Empty(scan.Conversations);
        Assert.Contains(scan.Warnings, x => x.Contains("conflicting", StringComparison.Ordinal));
    }

    [Fact]
    public void OptionalHistoryJoinsOnlyByExecutionIdAndPicksTheNewestQuestOnTies()
    {
        foreach (var id in new[] { "exec", "design", "editor" })
            Put(Sdk + id + ".jsonl", """{"type":"user","message":{"content":"fallback"}}""");
        using (var db = Database())
        {
            Execute(db, "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value TEXT)");
            Add(db, "lingma.chat.localHistory.workspace.quest",
                """[{"sessionId":"editor","title":"Quest history","timestamp":1700000000000}]""");
            Add(db, "lingma.chat.localHistory.workspace",
                """
                [{"sessionId":"exec","title":"Local title"},{"id":"editor","title":"Tied","timestamp":1700000000},
                 {"id":"editor","title":"Old","timestamp":100}]
                """);
            Add(db, "aicoding.questTaskListSnapshot",
                """{"folders":[{"tasks":[{"executionSessionId":"exec","designSessionId":"design","id":"task","name":"  Real\n title "}]}]}""");
            Add(db, "aicoding.questArchivedTaskList", """["task"]""");
            Add(db, "lingma.chat.localHistory.broken", "{");
            Add(db, "lingma.chat.localHistory.large", """[{"id":"design","title":"ignored"}]""" + new string(' ', 2 << 20));
        }

        Assert.All(Scan(false).Conversations, x => Assert.Equal("fallback", x.Title));
        var scan = Scan();
        var chats = scan.Conversations.ToDictionary(x => x.SourceId);
        Assert.Equal("Real title", chats["exec"].Title);
        Assert.True(chats["exec"].Archived);
        Assert.False(chats["design"].Archived);
        Assert.Equal("fallback", chats["design"].Title);
        Assert.Equal("Quest history", chats["editor"].Title);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), chats["editor"].Updated);
        Assert.Contains(scan.Warnings, x => x.Contains("malformed Qoder history", StringComparison.Ordinal));
    }

    [Fact]
    public void UntrustedHistoryViewCannotRenameConversation()
    {
        Put(Ide + "session.jsonl", """{"type":"user","message":{"content":"visible"}}""");
        using (var db = Database())
            Execute(db, """
                CREATE VIEW ItemTable AS SELECT 'lingma.chat.localHistory.fake' AS key,
                    '[{"id":"session","title":"fabricated"}]' AS value
                """);
        var scan = Scan();
        Assert.Equal("visible", Assert.Single(scan.Conversations).Title);
        Assert.Contains(scan.Warnings, x => x.Contains("index", StringComparison.Ordinal));
    }

    private SqliteConnection Database()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = PathFor("ui/globalStorage/state.vscdb"), Pooling = false
        }.ToString());
        db.Open();
        return db;
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Add(SqliteConnection db, string key, string json)
    {
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO ItemTable (key,value) VALUES ($key,$value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", json);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void LegacyPendingOnlyAndDamagedV2ForbidsFallback()
    {
        Put(Schedules + "tasks.v1.json", """
            {"version":1,"tasks":[
              {"id":"a","status":"pending","payload":{"message":" review "},"timezone":"UTC","fireAt":"2026-01-02T03:04:00Z"},
              {"id":"b","status":"running","prompt":"busy"},
              {"id":"c","status":"pending","deletedAt":1,"prompt":"gone"}
            ]}
            """);
        Assert.Empty(Scan(false).Drafts);
        var draft = Assert.Single(Scan().Drafts);
        Assert.Equal(new Draft(ImportKind.Schedule, "qoder:schedule:a", "Qoder schedule a", "review",
            "2026-01-02T03:04:00.0000000+00:00", "UTC"), draft);
        Assert.False(draft.Enabled);
        foreach (var damaged in new[] { "{", """{"version":2,"tasks":[]}""", """{"version":1,"tasks":[],"runs":[]}""" })
        {
            Put(Schedules + "tasks.v2.json", damaged);
            var scan = Scan();
            Assert.Empty(scan.Drafts);
            Assert.Contains(scan.Warnings, x => x.Contains("V1 was not used", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void V2FiltersTerminalDuplicatesAndUnsafePromptsAndCopiesNoRunData()
    {
        Put(Schedules + "tasks.v2.json", """
            {"version":2,"runs":[{"content":"private"}],"tasks":[
              {"id":"a","lifecycle":"paused","prompt":" check ","title":" One\n task ","timezone":"UTC","schedule":{
                 "startAt":"2026-08-20T01:00:00Z","timezone":"Asia/Shanghai","repeat":{"frequency":"daily","time":"09:30"}}},
              {"id":"b","lifecycle":"completed","prompt":"skip"},
              {"id":"b","lifecycle":"active","prompt":"repeat"},
              {"id":"c","lifecycle":"active","cancelledAt":123,"prompt":"removed"},
              {"id":"d","lifecycle":"active","prompt":"malformed\u202e"},
              {"id":"e","lifecycle":"active","prompt":" "},
              {"id":"f","status":"pending","enabled":false,"payload":{"message":"check later"}}
            ]}
            """);
        var scan = Scan();
        Assert.Collection(scan.Drafts,
            x => Assert.Equal(new Draft(ImportKind.Schedule, "qoder:schedule:a", "One task", "check",
                "30 9 * * *", "Asia/Shanghai"), x),
            x => Assert.Equal(new Draft(ImportKind.Schedule, "qoder:schedule:f", "Qoder schedule f", "check later"), x));
        Assert.All(scan.Drafts, x => Assert.False(x.Enabled));
        Assert.Contains(scan.Warnings, x => x.Contains("unsupported timing", StringComparison.Ordinal));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(scan.Drafts));
    }

    [Theory]
    [InlineData("""{"frequency":"weekly","time":"00:12","weekdays":[6,0,1,1]}""", "12 0 * * sun,mon,sat")]
    [InlineData("""{"frequency":"weekly","time":"00:12","weekdays":[7]}""", null)]
    [InlineData("""{"frequency":"daily","time":"24:00"}""", null)]
    [InlineData("""{"frequency":"every-hour","minute":22}""", "22 * * * *")]
    [InlineData("""{"frequency":"every-hour","minute":true}""", null)]
    [InlineData("""{"frequency":"interval","minutes":15}""", "5,20,35,50 * * * *")]
    [InlineData("""{"frequency":"interval","minutes":5}""", "*/5 * * * *")]
    [InlineData("""{"frequency":"interval","minutes":240}""", "5 1,5,9,13,17,21 * * *")]
    [InlineData("""{"frequency":"interval","minutes":1440}""", "5 9 * * *")]
    [InlineData("""{"frequency":"interval","minutes":90}""", null)]
    [InlineData("""{"frequency":"interval","minutes":7}""", null)]
    [InlineData("""{"frequency":"none"}""", "2026-08-20T01:05:00.0000000+00:00")]
    public void RepeatsMapOnlyWhenRepresentable(string repeat, string? expected)
    {
        Put(Schedules + "tasks.v2.json", $$$"""
            {"version":2,"runs":[],"tasks":[{"id":"one","lifecycle":"active","prompt":"review",
             "schedule":{"startAt":"2026-08-20T01:05:00Z","timezone":"Asia/Shanghai","repeat":{{{repeat}}} }}]}
            """);
        var scan = Scan();
        Assert.Equal(expected, Assert.Single(scan.Drafts).Schedule);
        Assert.Equal(expected == null, scan.Warnings.Count > 0);
    }
}
