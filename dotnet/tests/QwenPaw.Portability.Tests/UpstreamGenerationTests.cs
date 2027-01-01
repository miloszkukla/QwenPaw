using System.Text.Json;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class UpstreamHistoryPathTests
{
    private void RegisteredGeneration()
    {
        Agent("history.db");
        Put("chats.json", """
            {"chats":[{"id":"current","session_id":"shared","user_id":"local","storage_id":"owner"}]}
            """);
    }

    private void EarlierGenerations()
    {
        RegisteredGeneration();
        using var db = Open(Database("history.db", "first exchange", "writer"));
        Add(db, "second exchange", "writer", "shared\u001fcontext:1");
        Add(db, "another branch", "writer", "shared\u001fcontext:12");
        Add(db, "another agent", "other", "shared\u001fcontext:1");
    }

    private void AssertGenerations(int suppressed, params string[] visible)
    {
        var original = Stamp();
        var plan = Preview();
        var agent = Assert.Single(plan.Agents);
        Assert.Equal(1, agent.Chats);
        Assert.Equal(visible.Length, agent.Messages);
        Assert.Equal(suppressed, agent.SuppressedLegacyGenerations);
        Assert.Equal(original, Stamp());

        var report = Apply(plan);
        Assert.Equal(agent.SuppressedLegacyGenerations, report.SuppressedLegacyGenerations);
        Assert.Equal(agent.Messages, report.Messages);
        Assert.Equal(plan.Warnings, report.Warnings);
        Assert.Contains(report.Warnings, message => message.Contains($"{suppressed} older or unverified Scroll"));
        Assert.Equal(original, Stamp());
        using var store = new PawStore(Target);
        var chat = Assert.Single(store.Chats("writer", includeArchived: true));
        Assert.Equal("shared", chat.SessionId);
        Assert.Equal(visible, store.History(chat.Id).Select(m => m.Text));
    }

    [Theory]
    [InlineData(0, "first exchange")]
    [InlineData(1, "second exchange")]
    [InlineData(12, "another branch")]
    public void ExplicitContextGenerationSelectsOnlyTheSavedSession(int generation, string expected)
    {
        EarlierGenerations();
        Put("sessions/console/local_shared.json", JsonSerializer.Serialize(new { _context_generation = generation }));
        AssertGenerations(2, expected);
    }

    [Fact]
    public void SavedScrollIndexCanIdentifyAnEarlierBranch()
    {
        EarlierGenerations();
        Put("sessions/local_shared.json", """
            {"agent":{"scroll":{"index":{"session_id":"shared\u001fcontext:1","agent_id":"writer"}}}}
            """);
        AssertGenerations(2, "second exchange");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"_context_generation\":2}")]
    [InlineData("{\"agent\":{\"state\":{\"context\":[]}}}")]
    public void AmbiguousOrEmptyGenerationsNeverFallBackToOldOrLargestHistory(string? saved)
    {
        EarlierGenerations();
        if (saved != null) Put("sessions/local_shared.json", saved);
        AssertGenerations(3);
    }

    [Fact]
    public void NoRowsForTheCurrentGenerationUsesOnlyItsSavedLiveMessages()
    {
        RegisteredGeneration();
        Database("history.db", "first exchange", "writer");
        Put("sessions/local_shared.json", """
            {"_context_generation":1,"agent":{"state":{"context":[{"role":"user","content":"after reset"}]}}}
            """);
        AssertGenerations(1, "after reset");
    }

    [Theory]
    [InlineData("shared\u001fcontext:1", "other", 1)]
    [InlineData("another\u001fcontext:1", "writer", 1)]
    [InlineData("shared\u001fcontext:12", "writer", 1)]
    [InlineData("shared\u001fcontext:1", "writer", -1)]
    [InlineData("shared\u001fcontext:1", "writer", "one")]
    public void ACheckpointCannotRedirectLegacyHistory(string id, string owner, object generation)
    {
        EarlierGenerations();
        Put("sessions/local_shared.json", JsonSerializer.Serialize(new
        {
            _context_generation = generation,
            agent = new { scroll = new { index = new { session_id = id, agent_id = owner } } }
        }));
        var original = Stamp();
        Assert.Throws<InvalidDataException>(() => Preview());
        Assert.Equal(original, Stamp());
        NoPublication();
    }

    [Theory]
    [InlineData("shared-context:1")]
    [InlineData("shared\u001fcontext:one")]
    [InlineData("shared\u001fcontext:01")]
    [InlineData("shared\u001fcontext:1.other")]
    [InlineData("shared\u001fcontext:0")]
    public void SimilarNamesRemainIndependentLegacySessions(string name)
    {
        RegisteredGeneration();
        using (var history = Open(Database("history.db", "regular"))) Add(history, "unrelated", session: name);
        var plan = Preview();
        Assert.Equal(0, Assert.Single(plan.Agents).SuppressedLegacyGenerations);
        Assert.Equal(2, Apply(plan).Chats);
        using var store = new PawStore(Target);
        var other = Assert.Single(store.Chats("writer"), c => c.SessionId == name);
        Assert.Equal("regular", Assert.Single(store.History("current")).Text);
        Assert.Equal("unrelated", Assert.Single(store.History(other.Id)).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewAndApplyOmitTheSameHistoryWithoutReportingItsContents(bool empty)
    {
        EarlierGenerations();
        Put("sessions/local_shared.json", """{"agent":{"state":{"context":[{"role":"user","content":"stale snapshot"}]}}}""");
        using (var db = Open(Path.Combine(Source, "transcripts/owner.db")))
        {
            Execute(db, """
                PRAGMA application_id = 0x51504345;
                PRAGMA user_version = 1;
                CREATE TABLE transcript_sessions(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
                INSERT INTO transcript_sessions VALUES ('shared','local','console','owner');
                CREATE TABLE transcript_turns(session_id TEXT, turn_id TEXT, turn_seq INTEGER, status TEXT,
                    created_at TEXT, finished_at TEXT, replaces_turn_id TEXT);
                INSERT INTO transcript_turns SELECT 'shared',id,n,status,'2026-03-04','2026-03-04',replaces FROM
                    (SELECT 'earlier' id,1 n,'completed' status,NULL replaces
                    UNION ALL SELECT 'visible',2,'completed',NULL
                    UNION ALL SELECT 'failed',3,'failed','visible');
                CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
                CREATE TABLE event_log(seq INTEGER PRIMARY KEY, event_type TEXT, turn_id TEXT, payload_json TEXT, idempotency_key TEXT);
                INSERT INTO event_log VALUES (2,'turn.started','earlier','{}','turn:earlier:started'),
                    (4,'runtime.committed',NULL,'{"reason":"clear"}','clear'),
                    (6,'turn.started','visible','{}','turn:visible:started'),
                    (9,'turn.started','failed','{}','turn:failed:started');
                CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER,
                    role TEXT, payload_json TEXT, created_at TEXT, superseded_at TEXT);
                CREATE VIEW transcript_message_payloads AS SELECT * FROM transcript_messages;
                INSERT INTO transcript_messages SELECT session_id,turn_id,turn_id,0,'user',
                    json_object('type','message','content',json_array(json_object('type','text','text','content ' || turn_id))),
                    created_at,NULL FROM transcript_turns;
                """);
            if (empty)
                Execute(db, "INSERT INTO event_log VALUES (11,'runtime.committed',NULL,'{\"reason\":\"clear\"}','last')");
        }

        var original = Stamp();
        var plan = Preview();
        var agent = Assert.Single(plan.Agents);
        Assert.Equal(1, agent.Chats);
        Assert.Equal(empty ? 0 : 1, agent.Messages);
        Assert.Equal(empty ? 3 : 1, agent.ClearedMessages);
        Assert.Equal(empty ? 0 : 1, agent.ReplacedMessages);
        Assert.Equal(2, agent.SuppressedLegacyGenerations);
        Assert.DoesNotContain("content earlier", JsonSerializer.Serialize(plan));
        Assert.DoesNotContain("content failed", JsonSerializer.Serialize(plan));
        Assert.DoesNotContain("second exchange", JsonSerializer.Serialize(plan));

        var report = Apply(plan);
        Assert.Equal(agent.Messages, report.Messages);
        Assert.Equal(agent.ClearedMessages, report.ClearedMessages);
        Assert.Equal(agent.ReplacedMessages, report.ReplacedMessages);
        Assert.Equal(agent.SuppressedLegacyGenerations, report.SuppressedLegacyGenerations);
        Assert.Equal(plan.Warnings, report.Warnings);
        Assert.Equal(original, Stamp());
        using var store = new PawStore(Target);
        Assert.Single(store.Chats("writer", includeArchived: true));
        if (empty) Assert.Empty(store.History("current"));
        else Assert.Equal("content visible", Assert.Single(store.History("current")).Text);
    }
}
