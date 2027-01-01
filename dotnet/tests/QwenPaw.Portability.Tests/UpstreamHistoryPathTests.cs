using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class UpstreamHistoryPathTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-history-selection-");
    private string Source => Directory.CreateDirectory(Path.Combine(_root.FullName, "source")).FullName;
    private string Target => Path.Combine(_root.FullName, "target");
    private MigrationPlan Preview() => UpstreamMigration.Preview(Source, Token);
    private MigrationReport Apply(MigrationPlan plan) => UpstreamMigration.Apply(Source, Target, plan.Fingerprint, Token);

    private string Put(string path, string content)
    {
        var file = Path.Combine(Source, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private static object Running(object? path) => new
    {
        light_context_config = new { scroll_config = new { db_filename = path } }
    };

    private void Agent(object? path) => Put("agent.json", JsonSerializer.Serialize(new { id = "writer", running = Running(path) }));

    private static SqliteConnection Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, params string[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i]);
        command.ExecuteNonQuery();
    }

    private const string Schema = """
        CREATE TABLE conversation_history(
            seq INTEGER PRIMARY KEY, session_id TEXT, agent_id TEXT, kind TEXT, role TEXT, content TEXT);
        """;

    private static void Add(SqliteConnection db, string content, string owner = "", string session = "shared") =>
        Execute(db, """
            INSERT INTO conversation_history(session_id, agent_id, kind, role, content)
            VALUES ($1, $2, 'context_msg', 'user', $3)
            """, session, owner, content);

    private string Database(string relative, string content, string owner = "")
    {
        var file = Path.Combine(Source, relative);
        using var db = Open(file);
        Execute(db, Schema);
        Add(db, content, owner);
        return file;
    }

    private static string[] Messages(PawStore store, string agent = "writer") =>
        store.Chats(agent).SelectMany(chat => store.History(chat.Id)).Select(row => row.Text).ToArray();

    private static byte[] SourceHash(string path)
    {
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(source);
    }

    private string[] Stamp() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path =>
            $"{path}\n{File.GetLastWriteTimeUtc(path):O}\n{Convert.ToHexString(SourceHash(path))}").ToArray();

    private void NoPublication()
    {
        Assert.False(Directory.Exists(Target));
        Assert.Empty(_root.EnumerateDirectories(".qwenpaw-transfer-*"));
    }

    [Theory]
    [InlineData("events.db", "events.db")]
    [InlineData(" state/events.db ", "state/events.db")]
    [InlineData(@"state\sub\history.sqlite3", "state/sub/history.sqlite3")]
    [InlineData("./archive//./old history.sqlite", "archive/old history.sqlite")]
    [InlineData("资料/会话.db", "资料/会话.db")]
    [InlineData("history-1.db", "history-1.db")]
    [InlineData("records/day-1/scroll.DB", "records/day-1/scroll.DB")]
    public void NormalizesTheReviewedWorkspaceRelativeSourceAndNeverCombinesTheDefault(string value, string relative)
    {
        Agent(value);
        Database(relative, "selected");
        Put("history.db", "unrelated non-SQLite data");
        var before = Stamp();
        var plan = Preview();
        var agent = Assert.Single(plan.Agents);
        Assert.Equal(1, agent.Messages);
        Assert.Equal("agent.json", agent.Scroll!.Source);
        Assert.Contains(relative, agent.Files);
        Assert.DoesNotContain("history.db", agent.Files);
        Assert.Contains(plan.Warnings, x => x.Contains("writer") && x.Contains("agent.json") && x.Contains(relative));
        Assert.Equal(plan.Fingerprint, Preview().Fingerprint);
        Assert.Equal(before, Stamp());
        NoPublication();
        Put("history.db", "unused default changed");
        Assert.Equal(plan.Fingerprint, Preview().Fingerprint);
        var updated = Stamp();
        var report = Apply(plan);
        Assert.Equal(plan.Warnings, report.Warnings);
        Assert.Equal(updated, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal(["selected"], Messages(store));
        Assert.DoesNotContain(relative, store.Setting("scroll-options:writer")!);
        Assert.False(File.Exists(Path.Combine(Target, relative)));
    }

    [Theory]
    [InlineData("history.db")]
    [InlineData("./history.db")]
    [InlineData(@" .\history.db ")]
    public void ADefaultFilenameIsCapturedExactlyOnce(string value)
    {
        Agent(value);
        Database("history.db", "default history");
        var before = Stamp();
        var plan = Preview();
        Assert.Single(Assert.Single(plan.Agents).Files, item => item == "history.db");
        Assert.DoesNotContain(plan.Warnings, message => message.Contains("custom history path"));
        Assert.Equal(1, Apply(plan).Messages);
        Assert.Equal(before, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal(["default history"], Messages(store));
    }

    [Fact]
    public void LegacySingleWorkspaceInheritsItsRootScrollFilename()
    {
        Put("config.json", JsonSerializer.Serialize(new { agents = new { running = Running(@"state\older.db") } }));
        Database("state/older.db", "former default");
        var plan = Preview();
        Assert.Equal("config.json", Assert.Single(plan.Agents).Scroll!.Source);
        Assert.Contains("state/older.db", plan.Agents[0].Files);
        Assert.Equal(1, Apply(plan).Messages);
        using var store = new PawStore(Target);
        Assert.Equal(["former default"], Messages(store, "default"));
    }

    [Fact]
    public void InheritedPathsAreIndependentPerOwnerAndAnyAgentFileReplacesRootDefaults()
    {
        Put("config.json", JsonSerializer.Serialize(new
        {
            agents = new
            {
                running = Running(@"state\events.sqlite"),
                profiles = new
                {
                    left = new { workspace_dir = "workspaces/a" },
                    right = new { workspace_dir = "workspaces/b" },
                    unique = new { workspace_dir = "workspaces/c" },
                    minimal = new { workspace_dir = "workspaces/d" }
                }
            }
        }));
        Put("workspaces/c/agent.json", JsonSerializer.Serialize(new { id = "unique", running = Running("my.db") }));
        Put("workspaces/d/agent.json", """{"id":"minimal","running":{}}""");
        foreach (var (folder, owner) in new[] { ("a", "left"), ("b", "right") })
        {
            string path = Database($"workspaces/{folder}/state/events.sqlite", owner, owner);
            using var db = Open(path);
            Add(db, "wrong owner", owner == "left" ? "right" : "left");
        }
        Database("workspaces/c/my.db", "overridden");
        Database("workspaces/c/state/events.sqlite", "ignored inherited data");
        Database("workspaces/d/state/events.sqlite", "ignored inherited data");
        Database("workspaces/d/history.db", "standard");
        var before = Stamp();
        var plan = Preview();
        var agents = plan.Agents.ToDictionary(a => a.Id);
        Assert.Equal(4, agents.Count);
        foreach (var owner in new[] { "left", "right" })
        {
            Assert.Equal("config.json", agents[owner].Scroll!.Source);
            Assert.Contains("state/events.sqlite", agents[owner].Files);
            Assert.Contains(plan.Warnings, x => x.Contains(owner) && x.Contains("config.json"));
        }
        Assert.Contains("my.db", agents["unique"].Files);
        Assert.Equal("agent.json", agents["unique"].Scroll!.Source);
        Assert.Null(agents["minimal"].Scroll);
        Assert.Contains("history.db", agents["minimal"].Files);
        var report = Apply(plan);
        Assert.Equal(4, report.Chats);
        Assert.Equal(4, report.Messages);
        Assert.Equal(before, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal(["left"], Messages(store, "left"));
        Assert.Equal(["right"], Messages(store, "right"));
        Assert.Equal(["overridden"], Messages(store, "unique"));
        Assert.Equal(["standard"], Messages(store, "minimal"));
    }

    [Fact]
    public void MissingCustomDatabaseIsReportedAndItsAppearanceInvalidatesAReview()
    {
        Agent("state/events.db");
        Database("history.db", "unrelated history");
        Put("chats.json", """{"chats":[{"id":"current","session_id":"shared"}]}""");
        var before = Preview();
        var agent = Assert.Single(before.Agents);
        Assert.Equal(0, agent.Messages);
        Assert.DoesNotContain("history.db", agent.Files);
        Assert.Contains(before.Warnings, note => note.Contains("Missing state/events.db"));
        Database("state/events.db", "recovered");
        Assert.Throws<InvalidDataException>(() => Apply(before));
        NoPublication();
        var now = Preview();
        Assert.NotEqual(before.Fingerprint, now.Fingerprint);
        Assert.Equal(1, Apply(now).Messages);
        using var store = new PawStore(Target);
        Assert.Equal("recovered", Assert.Single(store.History("current")).Text);
    }

    [Theory]
    [InlineData("native", "qwenpaw")]
    [InlineData("scroll", "external")]
    public void DisabledRecallKeepsImportedConversationsOwnerVisible(string strategy, string backend)
    {
        Put("agent.json", JsonSerializer.Serialize(new
        {
            id = "writer",
            backend,
            running = new
            {
                light_context_config = new { strategy, scroll_config = new { db_filename = "archive/history.db" } }
            }
        }));
        Database("archive/history.db", "owner data");
        var plan = Preview();
        var agent = Assert.Single(plan.Agents);
        Assert.False(agent.Scroll!.Enabled);
        Assert.Contains("archive/history.db", agent.Files);
        Assert.Equal(1, Apply(plan).Messages);
        using var store = new PawStore(Target);
        Assert.Equal(["owner data"], Messages(store));
    }

    [Fact]
    public void SwitchingToByteIdenticalDataAtAnotherPathRequiresANewPreview()
    {
        Agent("archive/one.db");
        var original = Database("archive/one.db", "same data");
        File.Copy(original, Path.Combine(Source, "archive/two.db"));
        var first = Preview();
        Agent("archive/two.db");
        Assert.Throws<InvalidDataException>(() => Apply(first));
        NoPublication();
        var second = Preview();
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Contains("archive/two.db", second.Agents[0].Files);
        File.Delete(Path.Combine(Source, "archive/two.db"));
        Assert.Throws<InvalidDataException>(() => Apply(second));
        NoPublication();
    }

    public void Dispose() => _root.Delete(true);
}
