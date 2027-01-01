using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed class ImportTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-migrate-");
    private readonly PawStore _store;
    private readonly string _source;

    public ImportTests()
    {
        _store = new PawStore(Path.Combine(_root.FullName, "native"));
        _store.SaveProvider(new("p", "Local", ProviderKind.Ollama, "http://localhost:11434", "test"));
        _store.SaveAgent(new("native", "Helper", "", "p"));
        _source = Directory.CreateDirectory(Path.Combine(_root.FullName, "upstream")).FullName;
    }

    private SqliteConnection Open(string filename)
    {
        var path = Path.Combine(_source, filename);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection source, string sql)
    {
        using var command = source.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // The upstream fixture keeps its SQLite writer open to exercise the WAL path.
    // Windows requires readers to share the writer's existing access.
    internal static byte[] SourceBytes(string path)
    {
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[checked((int)source.Length)];
        source.ReadExactly(bytes);
        return bytes;
    }

    private void Registry(params object[] entries)
    {
        File.WriteAllBytes(Path.Combine(_source, "chats.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { version = 1, chats = entries }));
    }

    // Mirrors the upstream event database's projected message view. Insertion
    // order differs from display order, both within and across turns.
    private const string Transcript = """
        PRAGMA journal_mode = WAL;
        PRAGMA application_id = 0x51504345;
        PRAGMA user_version = 1;
        CREATE TABLE transcript_sessions(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
        CREATE TABLE transcript_turns(session_id TEXT, turn_id TEXT, turn_seq INTEGER, status TEXT, created_at TEXT, finished_at TEXT);
        CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
        CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER, role TEXT,
            envelope_json TEXT, created_at TEXT DEFAULT '2025-11-02T11:02:01Z', superseded_at TEXT);
        CREATE TABLE transcript_blocks(session_id TEXT, message_id TEXT, ordinal INTEGER, payload_json TEXT);
        CREATE VIEW transcript_message_payloads AS SELECT m.*, json_set(m.envelope_json, '$.content', json((
            SELECT coalesce(json_group_array(json(payload_json)), '[]') FROM (
                SELECT b.payload_json FROM transcript_blocks b WHERE b.session_id=m.session_id
                AND b.message_id=m.message_id ORDER BY b.ordinal
            )
        ))) AS payload_json FROM transcript_messages m;
        INSERT INTO transcript_sessions VALUES ('session','user','telegram','real_storage');
        INSERT INTO transcript_turns VALUES
            ('session','T2',2,'running','2025-11-02T11:03:00Z',NULL),
            ('session','T1',1,'completed','2025-11-02T11:02:00Z','2025-11-02T11:02:20Z');
        INSERT INTO projection_turn_usage VALUES
            ('session','T1','{"usage":{"provider_id":"dashscope","model_name":"qwen","prompt_tokens":15,"completion_tokens":9,"cache_read_tokens":5}}');
        INSERT INTO transcript_messages(session_id,turn_id,message_id,ordinal,role,envelope_json,superseded_at) VALUES
            ('session','T2','partial',1,'assistant','{"type":"message","status":"in_progress"}',NULL),
            ('session','T1','superseded',0,'user','{"type":"message"}','2025-11-02T11:03:10Z'),
            ('session','T1','final',5,'assistant','{"type":"message","status":"completed"}',NULL),
            ('session','T1','call',3,'assistant','{"type":"plugin_call"}',NULL),
            ('session','T1','think',2,'assistant','{"type":"reasoning"}',NULL),
            ('session','T1','output',4,'tool','{"type":"plugin_call_output"}',NULL),
            ('session','T1','initial',1,'user','{"type":"message"}',NULL);
        INSERT INTO transcript_blocks VALUES
            ('session','initial',1,'{"type":"image","image_url":"data:image/png;base64,eA=="}'),
            ('session','initial',2,'{"type":"file","filename":"outside","file_url":"file:///outside"}'),
            ('session','initial',0,'{"type":"text","text":"Hello!"}'),
            ('session','call',0,'{"type":"data","data":{"call_id":"c","name":"read_file","arguments":{"path":"notes"}}}'),
            ('session','output',0,'{"type":"data","data":{"call_id":"c","name":"read_file","output":"result"}}'),
            ('session','think',0,'{"type":"text","text":"checking"}'),
            ('session','final',0,'{"type":"text","text":"⟦ Topic ⟧\nOkay."}'),
            ('session','partial',0,'{"type":"text","text":"Incomplete"}');
        """;

    [Fact]
    public void ReadsUncheckpointedWalCatalogAndStructuredBlocksWithoutEditingSources()
    {
        Registry(new
        {
            id = "chat", session_id = "session", user_id = "user", channel = "telegram",
            name = "Imported", pinned = true, archived_at = "2025-11-02T11:05:00Z",
            parent_chat_id = "old-chat", group_id = "project", source = "cron"
        });
        using (var catalog = Open("transcript_catalog.db"))
            Execute(catalog, """
                CREATE TABLE transcript_files(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
                INSERT INTO transcript_files VALUES ('session','user','telegram','real_storage');
                """);
        using var upstream = Open("transcripts/real_storage.db");
        Execute(upstream, Transcript);
        var files = Directory.GetFiles(_source, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, SourceBytes);
        Assert.Contains(files.Keys, file => file.EndsWith("-wal"));
        Assert.Equal(new ImportResult(1, 6, 0) { ReplacedMessages = 1 }, _store.ImportUpstream(_source, "native"));
        var chat = Assert.Single(_store.Chats("native", true));
        Assert.True(chat.Archived);
        Assert.True(chat.Pinned);
        Assert.Equal("old-chat", chat.ParentChatId);
        Assert.Equal("project", chat.GroupId);
        Assert.Equal("cron", chat.Source);
        Assert.Equal("real_storage", chat.StorageId);
        var messages = _store.History("chat");
        Assert.Equal(["initial", "think", "call", "output", "final", "partial"], messages.Select(m => m.Id));
        Assert.Equal("Hello!\n[outside: file:///outside]", messages[0].Text);
        Assert.Equal(new Attachment("image", "image/png", "eA=="), Assert.Single(messages[0].Attachments!));
        Assert.Equal("checking", messages[1].Reasoning);
        Assert.Equal(new ToolCall("c", "read_file", """{"path":"notes"}"""), Assert.Single(messages[2].ToolCalls!));
        Assert.Equal("c", messages[3].ToolCallId);
        Assert.Equal("result", messages[3].Text);
        Assert.Equal("⟦ Topic ⟧\nOkay.", messages[4].Text);
        Assert.True(messages[5].IsPartial);
        var runs = _store.Runs("chat");
        Assert.Equal(RunState.Interrupted, runs[0].State);
        Assert.Equal(new TokenUsage(15, 9, 5), runs[1].Usage);
        Assert.Equal("dashscope", runs[1].ProviderId);
        Assert.Equal("qwen", runs[1].Model);
        Assert.Equal(new ImportResult(0, 0, 1), _store.ImportUpstream(_source, "native"));
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(_source, "*", SearchOption.AllDirectories).Order());
        foreach (var (path, contents) in files)
            Assert.Equal(contents, SourceBytes(path));
    }

    [Fact]
    public void OwnerMismatchRollsBackEarlierRegistryEntries()
    {
        Registry(new { id = "first", session_id = "other" },
            new { id = "chat", storage_id = "real_storage", session_id = "session", user_id = "wrong", channel = "telegram" });
        using var upstream = Open("transcripts/real_storage.db");
        Execute(upstream, Transcript);
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
        Assert.Empty(_store.Chats("native", true));
        Assert.Empty(_store.Runs());
    }

    [Theory]
    [InlineData("../real_storage")]
    [InlineData(@"..\real_storage")]
    [InlineData("CON")]
    [InlineData("LPT2")]
    public void RejectsUnsafeStorageBindings(string storageId)
    {
        Registry(new { id = "chat", session_id = "session", storage_id = storageId });
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
        Assert.Empty(_store.Chats("native"));
    }

    [Fact]
    public void RejectsLinkedTranscriptDirectory()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows test environments may lack the symbolic-link privilege.
        Registry(new { id = "chat", session_id = "session" });
        var outside = Directory.CreateDirectory(Path.Combine(_root.FullName, "outside"));
        Directory.CreateSymbolicLink(Path.Combine(_source, "transcripts"), outside.FullName);
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
    }

    [Fact]
    public void ImportsLegacyScrollHeadlinesAndParallelToolsOnceWithoutMixingAgents()
    {
        Registry(new { id = "chat", session_id = "session", user_id = "user" });
        using var db = Open("history.db");
        Execute(db, """
            CREATE TABLE conversation_history(
                seq INTEGER PRIMARY KEY, session_id TEXT, agent_id TEXT, kind TEXT, role TEXT,
                name TEXT, content TEXT, tool_call_id TEXT, tool_input TEXT, tool_state TEXT,
                headline TEXT, blocks TEXT, created_at TEXT, dedup_key TEXT);
            INSERT INTO conversation_history VALUES
                (2,'session','native','model_turn','assistant','second','⟦ Read notes ⟧','b','{}',NULL,
                    'Read notes','[{"type":"tool_call","id":"a","name":"first","input":{}},{"type":"tool_call","id":"b","name":"second","input":{"x":2}}]',NULL,'call'),
                (1,'session','native','context_msg','user',NULL,'Hello',NULL,NULL,NULL,NULL,NULL,'2025-10-12T10:00:00Z','user'),
                (3,'session','native','tool_result','assistant','first','Output','a',NULL,NULL,NULL,NULL,NULL,NULL),
                (4,'session','native','tool_result','assistant','second','Error','b',NULL,'failed',NULL,NULL,NULL,NULL),
                (5,'orphan',NULL,'model_turn','assistant',NULL,'Done',NULL,NULL,NULL,'Completion',NULL,NULL,NULL),
                (6,'session','foreign','context_msg','user',NULL,'Foreign',NULL,NULL,NULL,NULL,NULL,NULL,NULL),
                (7,'foreign','foreign','model_turn','assistant',NULL,'Secret',NULL,NULL,NULL,NULL,NULL,NULL,NULL);
            """);
        var before = SourceBytes(Path.Combine(_source, "history.db"));
        Assert.Equal(new ImportResult(2, 5, 0), _store.ImportUpstream(_source, "native"));
        var messages = _store.History("chat");
        Assert.Equal([Role.User, Role.Assistant, Role.Tool, Role.Tool], messages.Select(m => m.Role));
        Assert.Equal("⟦ Read notes ⟧", messages[1].Text);
        Assert.Equal(["a", "b"], messages[1].ToolCalls!.Select(t => t.Id));
        Assert.Equal("a", messages[2].ToolCallId);
        Assert.True(messages[3].IsError);
        var orphan = Assert.Single(_store.Chats("native"), c => c.SessionId == "orphan");
        Assert.Equal("⟦ Completion ⟧\nDone", Assert.Single(_store.History(orphan.Id)).Text);
        Assert.Equal(new ImportResult(0, 0, 2), _store.ImportUpstream(_source, "native"));
        Assert.Equal(before, SourceBytes(Path.Combine(_source, "history.db")));
    }

    [Fact]
    public void ImportsOlderScrollSchemaWithoutOptionalToolOrOwnerColumns()
    {
        using var db = Open("history.db");
        Execute(db, """
            CREATE TABLE conversation_history(
                seq INTEGER PRIMARY KEY, session_id TEXT, kind TEXT, role TEXT, content TEXT, created_at TEXT);
            INSERT INTO conversation_history VALUES
                (1, 'old', 'context_msg', 'user', 'question', '2022-10-12T10:00:00Z'),
                (2, 'old', 'model_turn', 'assistant', 'answer', '2022-10-12T10:01:00Z');
            """);
        Assert.Equal(new ImportResult(1, 2, 0), _store.ImportUpstream(_source, "native"));
        var chat = Assert.Single(_store.Chats("native"));
        Assert.Equal(2022, chat.CreatedAt.Year);
        Assert.Equal(TimeSpan.FromMinutes(1), chat.UpdatedAt - chat.CreatedAt);
        Assert.Equal(["question", "answer"], _store.History(chat.Id).Select(m => m.Text));
    }

    private void Session(string path, string json)
    {
        var file = Path.Combine(_source, "sessions", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
    }

    [Fact]
    public void SessionJsonUsesTheRegistryOwnerAndSplitsParallelTools()
    {
        Registry(new { session_id = "room:1", user_id = "u/s", channel = "team:chat" });
        Session("u--s_room--1.json", "old copy should be ignored");
        Session("orphan.json", "no registry association");
        Session("team--chat/u--s_room--1.json", """
            {"agent":{"state":{"session_id":"other","context":[
                {"role":"system","content":"hidden"},
                {"role":"user","id":"r","content":"show notes","created_at":"2026-03-10T00:00:00Z"},
                {"role":"assistant","id":"r","content":[
                    {"type":"text","text":"I will read both."},
                    {"type":"tool_call","id":"a","name":"read","input":{"x":1}},
                    {"type":"tool_use","id":"b","name":"read","input":"{\"x\":2}"},
                    {"type":"tool_result","id":"a","name":"read","output":[{"type":"text","text":"first"}]},
                    {"type":"tool_result","id":"b","name":"read","output":"second","state":"failed"}]},
                {"role":"user","metadata":{"qwenpaw_tag":"auto_continue"},"content":"keep going"},
                {"role":"assistant","name":"external","content":[
                    {"type":"hint","source":"internal","hint":"never include"},
                    {"type":"hint","source":"qwenpaw_session_notice","hint":"visible"}]},
                {"role":"user","metadata":{"qwenpaw_tag":"scroll_memory"},"content":"obsolete banner"}
            ]}}}
            """);
        Assert.Equal(new ImportResult(1, 6, 0), _store.ImportUpstream(_source, "native"));
        var chat = Assert.Single(_store.Chats("native"));
        Assert.Equal("room:1", chat.SessionId);
        Assert.Equal("u/s", chat.UserId);
        var messages = _store.History(chat.Id);
        Assert.Equal(messages.Count, messages.Select(m => m.Id).Distinct().Count());
        Assert.Equal("r", messages[0].Id);
        Assert.Equal(2026, messages[0].CreatedAt.Year);
        Assert.Equal(2, messages[1].ToolCalls!.Length);
        Assert.Equal("""{"x":2}""", messages[1].ToolCalls![1].Arguments);
        Assert.Equal(("a", "first"), (messages[2].ToolCallId, messages[2].Text));
        Assert.True(messages[3].IsError);
        Assert.False(messages[4].IsRequest);
        Assert.Equal("visible", messages[5].Text);
        Assert.Equal(new ImportResult(0, 0, 1), _store.ImportUpstream(_source, "native"));
    }

    [Fact]
    public void FlatOneXMemoryDropsMarksAndUntrustedHints()
    {
        Registry(new { id = "test", session_id = "one", user_id = "one", channel = "" });
        Session("one.json", """
            {"memory":{"content":[[{"role":"user","content":[{"type":"text","text":"question"}]},["a"]],
                [{"role":"assistant","content":[{"type":"hint","hint":"hidden"}]},[]],
                {"role":"assistant","content":"answer"}]}}
            """);
        Assert.Equal(2, _store.ImportUpstream(_source, "native").Messages);
        Assert.Equal(["question", "answer"], _store.History("test").Select(m => m.Text));
    }

    [Fact]
    public void AmbiguousSanitizedNamesAndLinkedChannelsCannotCrossOwners()
    {
        Registry(new { id = "a", session_id = "a:b" }, new { id = "b", session_id = "a--b" });
        Session("a--b.json", "{}");
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
        Assert.Empty(_store.Chats("native"));
        Registry(new { id = "a", session_id = "a:b", channel = ".." });
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
        if (OperatingSystem.IsWindows()) return;
        Registry(new { id = "a", session_id = "a:b", channel = "console" });
        Directory.CreateSymbolicLink(Path.Combine(_source, "sessions", "console"), _root.FullName);
        Assert.Throws<InvalidDataException>(() => _store.ImportUpstream(_source, "native"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }
}
