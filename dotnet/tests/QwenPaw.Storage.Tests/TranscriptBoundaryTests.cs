using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed class TranscriptBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-transcript-");
    private readonly PawStore _store;
    private readonly string _source;
    private readonly SqliteConnection _transcript;
    private const string Time = "2026-03-04T05:06:07Z";
    private int _turn;
    private int _event;

    public TranscriptBoundaryTests()
    {
        _store = new PawStore(Path.Combine(_root.FullName, "native"));
        _store.SaveProvider(new("p", "Local", ProviderKind.Ollama, "http://localhost:11434", "test"));
        _store.SaveAgent(new("native", "Helper", "", "p"));
        _source = _root.CreateSubdirectory("upstream").FullName;
        File.WriteAllText(Path.Combine(_source, "chats.json"), """
            {"version":1,"chats":[{"id":"chat","storage_id":"chat","session_id":"s","user_id":"local","channel":"console"}]}
            """);
        _transcript = Open("transcripts/chat.db");
        // The QPCE v1 columns needed by CLEAR_SEQ and the public message projection.
        // Each message has one text block. Timestamps intentionally cannot disambiguate events.
        Execute(_transcript, """
            PRAGMA application_id = 0x51504345;
            PRAGMA user_version = 1;
            CREATE TABLE transcript_sessions(session_id TEXT, storage_id TEXT, user_id TEXT, channel TEXT);
            INSERT INTO transcript_sessions VALUES ('s','chat','local','console');
            CREATE TABLE event_log(seq INTEGER PRIMARY KEY AUTOINCREMENT, event_type TEXT, turn_id TEXT,
                payload_json TEXT, idempotency_key TEXT NOT NULL UNIQUE);
            CREATE TABLE transcript_turns(session_id TEXT, turn_seq INTEGER, turn_id TEXT, status TEXT,
                replaces_turn_id TEXT, created_at TEXT, finished_at TEXT);
            CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
            CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER,
                role TEXT, envelope_json TEXT, superseded_at TEXT, created_at TEXT);
            CREATE TABLE transcript_blocks(session_id TEXT, message_id TEXT, ordinal INTEGER, kind TEXT, payload_json TEXT);
            CREATE VIEW transcript_message_payloads AS
                SELECT m.*, json_set(m.envelope_json, '$.content', json_array(json(b.payload_json))) AS payload_json
                FROM transcript_messages m JOIN transcript_blocks b USING(session_id, message_id);
            """);
    }

    private SqliteConnection Open(string name)
    {
        string path = Path.Combine(_source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, params object?[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void Event(string type, string? turn, object payload, string? key = null) =>
        Execute(_transcript, """
            INSERT INTO event_log(event_type, turn_id, payload_json, idempotency_key) VALUES ($1,$2,$3,$4)
            """, type, turn, JsonSerializer.Serialize(payload), key ?? $"event:{++_event}");

    private void Turn(string id, string status = "completed", string? replaces = null, int? from = null)
    {
        Execute(_transcript, """
            INSERT INTO transcript_turns VALUES ('s',$1,$2,$3,$4,$5,$6)
            """, ++_turn, id, status, replaces, Time, status == "running" ? null : Time);
        var start = new Dictionary<string, object?>
        {
            ["turn_seq"] = _turn,
            ["created_at"] = Time,
            ["replaces_turn_id"] = replaces
        };
        if (from != null) start["replaces_from_ordinal"] = from;
        Event("turn.started", id, start, $"turn:{id}:started");
    }

    private void Message(string turn, int ordinal, object? metadata = null, bool superseded = false)
    {
        string id = $"{turn}.{ordinal}";
        var envelope = JsonSerializer.Serialize(new { type = "message", status = "completed", metadata });
        Execute(_transcript, """
            INSERT INTO transcript_messages VALUES ('s',$1,$2,$3,$4,$5,$6,$7);
            INSERT INTO transcript_blocks VALUES ('s',$2,0,'text',json_object('type','text','text','body ' || $2));
            """, turn, id, ordinal, ordinal % 2 == 0 ? "user" : "assistant", envelope, superseded ? Time : null, Time);
    }

    private void Pair(string id, string status = "completed", string? replaces = null, int? from = null)
    {
        Turn(id, status, replaces, from);
        Message(id, 0);
        Message(id, 1);
    }

    private void Clear(string? turn = null) => Event("runtime.committed", turn, new { reason = "clear" });

    private void AssertVisible(params string[] ids) => AssertVisible(0, 0, ids);

    private void AssertVisible(int cleared, int replaced, params string[] ids)
    {
        var before = Directory.GetFiles(_source, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, ImportTests.SourceBytes);
        Assert.Equal(new ImportResult(1, ids.Length, 0) { ClearedMessages = cleared, ReplacedMessages = replaced },
            _store.ImportUpstream(_source, "native"));
        var chat = Assert.Single(_store.Chats("native", includeArchived: true));
        Assert.Equal("chat", chat.Id);
        var snapshot = _store.GetSession("native", chat.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ids.Length, snapshot!.MessageCount);
        Assert.Equal(new ImportResult(0, 0, 1), _store.ImportUpstream(_source, "native"));
        Assert.Equal(snapshot, _store.GetSession("native", chat.Id, TestContext.Current.CancellationToken));

        var history = _store.History(chat.Id);
        Assert.Equal(ids, history.Select(m => m.Id));
        Assert.Equal(ids.Select(id => "body " + id), history.Select(m => m.Text));
        Assert.Equal(ids.Count(id => id[^1] is '0' or '2'), _store.UserMessageCount(chat.Id));
        Assert.Empty(_store.Search("native", "stale"));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(_source, "*", SearchOption.AllDirectories).Order());
        foreach (var (path, data) in before) Assert.Equal(data, ImportTests.SourceBytes(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommittedClearHidesTheWholeTurnEvenWhenTheReplyFollowsTheClear(bool inside)
    {
        Pair("stale");
        if (inside)
        {
            Turn("clearing");
            Message("clearing", 0);
            Clear("clearing");
            Message("clearing", 1);
        }
        else Clear();
        Pair("current");
        Event("runtime.committed", null, new { reason = "Clear" });
        Event("turn.completed", "current", new { reason = "clear" });
        AssertVisible(inside ? 4 : 2, 0, "current.0", "current.1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LatestBoundaryWinsAcrossClearRecordsAndCompletedResetReplies(bool replyLast)
    {
        void Reset()
        {
            Turn("reset");
            Message("reset", 0);
            Message("reset", 1, new { context_reset = true });
        }
        Pair("stale");
        if (replyLast) Clear();
        else Reset();
        Pair("stale-middle");
        if (replyLast) Reset();
        else Clear();
        Pair("after");
        AssertVisible(6, 0, "after.0", "after.1");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData("\"true\"")]
    [InlineData("null")]
    [InlineData("{\"context_reset\":true}")]
    public void OnlyTheJsonBooleanTrueIsAReset(string json)
    {
        Pair("earlier");
        Turn("candidate");
        Message("candidate", 0);
        Message("candidate", 1, new { context_reset = JsonElement.Parse(json) });
        AssertVisible("earlier.0", "earlier.1", "candidate.0", "candidate.1");
    }

    [Fact]
    public void UserNestedAndSupersededResetMarkersDoNotClearHistory()
    {
        Pair("earlier");
        Turn("candidate");
        Message("candidate", 0, new { context_reset = true });
        Message("candidate", 1, new { metadata = new { context_reset = true } });
        Message("candidate", 2);
        Message("candidate", 3, new { context_reset = true }, superseded: true);
        AssertVisible(0, 1, "earlier.0", "earlier.1", "candidate.0", "candidate.1", "candidate.2");
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("running")]
    public void OrdinaryIncompleteTurnsRemainButTheirResetReplyDoesNotClearHistory(string status)
    {
        Pair("earlier");
        Turn("candidate", status);
        Message("candidate", 0);
        Message("candidate", 1, new { context_reset = true });
        AssertVisible("earlier.0", "earlier.1", "candidate.0", "candidate.1");
    }

    [Fact]
    public void RestoredStartAfterClearMakesTheTurnVisibleOnceInTurnOrder()
    {
        Pair("stale");
        Pair("recovered");
        Clear();
        Pair("later");
        Event("turn.started", "recovered", new { created_at = Time, turn_seq = 2 }, "restore:turn:recovered");
        AssertVisible(2, 0, "recovered.0", "recovered.1", "later.0", "later.1");
    }

    [Fact]
    public void ResetReplyUsesItsLatestStartAndExcludesTheResetTurnItself()
    {
        Turn("reset");
        Message("reset", 0);
        Message("reset", 1, new { context_reset = true });
        Pair("stale-middle");
        Event("turn.started", "reset", new { created_at = Time, turn_seq = 1 }, "restore:turn:reset");
        Pair("after");
        AssertVisible(4, 0, "after.0", "after.1");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EmptyCurrentTranscriptNeverResurrectsStaleScrollOrJson(bool cleared, bool legacy)
    {
        if (cleared)
        {
            Pair("stale-transcript");
            Clear();
        }
        if (legacy)
        {
            using var db = Open("history.db");
            Execute(db, """
                CREATE TABLE conversation_history(seq INTEGER PRIMARY KEY, session_id TEXT, kind TEXT, role TEXT, content TEXT);
                INSERT INTO conversation_history VALUES (1,'s','context_msg','user','stale Scroll');
                """);
        }
        var sessions = Directory.CreateDirectory(Path.Combine(_source, "sessions", "console"));
        File.WriteAllText(Path.Combine(sessions.FullName, "local_s.json"), """
            {"agent":{"state":{"context":[{"id":"stale-file","role":"user","content":"stale JSON"}]}}}
            """);
        AssertVisible(cleared ? 2 : 0, 0);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void UnsuccessfulReplacementNeitherHidesTheOriginalNorExposesItsOwnDraft(string status)
    {
        Pair("original");
        Message("original", 2);
        Message("original", 3);
        Pair("stale-attempt", status, replaces: "original", from: 2);
        Event("harness.dispatch", "stale-attempt", new { harness = "qwenpaw" }, "delivery:stale-attempt:dispatch");
        Pair("next");
        AssertVisible(0, 2, "original.0", "original.1", "original.2", "original.3", "next.0", "next.1");
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("running")]
    public void OrdinalReplacementRetainsOnlyThePrefixBeforeTheCorrection(string status)
    {
        Pair("original");
        Message("original", 2, new { input_kind = "steer" });
        Message("original", 3);
        // No superseded_at markers yet. The canonical start identifies the correction even if
        // a later restore event for the same turn omits replaces_from_ordinal.
        Pair("replacement", status, replaces: "original", from: 2);
        Event("turn.started", "replacement", new { created_at = Time, turn_seq = 2, replaces_turn_id = "original" },
            "restore:turn:replacement");
        AssertVisible(0, 2, "original.0", "original.1", "replacement.0", "replacement.1");
    }

    [Fact]
    public void MissingReplacementOrdinalHidesTheWholeTargetAndNoOtherTurn()
    {
        Pair("earlier");
        Pair("stale-original");
        Pair("replacement", replaces: "stale-original");
        AssertVisible(0, 2, "earlier.0", "earlier.1", "replacement.0", "replacement.1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EventlessVersionOneProjectionStillImportsUnsupersededRows(bool hasReplacementColumn)
    {
        Pair("earlier");
        Message("earlier", 2, superseded: true);
        Pair("later", "running");
        Execute(_transcript, "DROP TABLE event_log");
        if (!hasReplacementColumn) Execute(_transcript, "ALTER TABLE transcript_turns DROP COLUMN replaces_turn_id");
        AssertVisible(0, 1, "earlier.0", "earlier.1", "later.0", "later.1");
    }

    [Fact]
    public void EventlessProjectionUsesItsPerMessageReplacementBoundary()
    {
        Pair("first");
        Message("first", 2, superseded: true);
        Message("first", 3, superseded: true);
        Pair("new", replaces: "first", from: 2);
        Execute(_transcript, "DROP TABLE event_log");
        AssertVisible(0, 2, "first.0", "first.1", "new.0", "new.1");
    }

    [Fact]
    public void ReplacementsOfReplacementsCannotResurrectAnEarlierTurn()
    {
        Pair("first");
        Message("first", 2);
        Message("first", 3);
        Pair("stale-second", replaces: "first", from: 2);
        Pair("final", replaces: "stale-second");
        AssertVisible(0, 4, "first.0", "first.1", "final.0", "final.1");
    }

    [Theory]
    [InlineData("DELETE FROM event_log WHERE turn_id = 'earlier'")]
    [InlineData("DELETE FROM event_log")]
    [InlineData("UPDATE event_log SET payload_json = '{\"replaces_from_ordinal\":-1}' WHERE turn_id = 'next'")]
    [InlineData("UPDATE event_log SET payload_json = '{\"replaces_from_ordinal\":\"2\"}' WHERE turn_id = 'next'")]
    [InlineData("UPDATE transcript_turns SET replaces_turn_id = 'missing' WHERE turn_id = 'next'")]
    [InlineData("UPDATE transcript_turns SET replaces_turn_id = 'next' WHERE turn_id = 'earlier'")]
    [InlineData("CREATE TABLE session_runtime(session_id TEXT, context_generation INTEGER); INSERT INTO session_runtime VALUES ('s',1)")]
    public void IncompleteOrMalformedEventMetadataCannotSilentlyUseProjectionOrder(string damage)
    {
        Pair("earlier");
        Pair("next", replaces: "earlier");
        Execute(_transcript, damage);
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
        Assert.Empty(_store.Chats("native", includeArchived: true));
    }

    public void Dispose()
    {
        _transcript.Dispose();
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
