using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed class TranscriptToolOutputTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-transcript-output-");
    private readonly PawStore _store;
    private readonly string _source;
    private readonly SqliteConnection _db;
    private readonly List<string> _ids = [];
    private const string Time = "2027-01-01T08:04:12.488653+00:00";
    private const string Wrapped = """
        [{"type": "text", "text": "Archive receipt\r\nLINDEN-33BD06F4\r\n用紙", "id": "c59c4b8ccea942bc9f16a38dafb50b0d", "created_at": "2027-01-01T09:04:12.476156", "finished_at": null}]
        """;

    public TranscriptToolOutputTests()
    {
        _store = new PawStore(Path.Combine(_root.FullName, "native"));
        _store.SaveProvider(new("p", "Local", ProviderKind.Ollama, "http://localhost:11434", "test"));
        _store.SaveAgent(new("native", "Helper", "", "p"));
        _source = _root.CreateSubdirectory("upstream").FullName;
        File.WriteAllText(Path.Combine(_source, "chats.json"), """
            {"version":1,"chats":[{"id":"chat","storage_id":"chat","session_id":"s","user_id":"local","channel":"console"}]}
            """);
        var directory = Directory.CreateDirectory(Path.Combine(_source, "transcripts"));
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "chat.db"),
            Pooling = false
        }.ToString());
        _db.Open();
        using var command = _db.CreateCommand();
        command.CommandText = """
            PRAGMA application_id = 0x51504345;
            PRAGMA user_version = 1;
            CREATE TABLE transcript_sessions(session_id TEXT, storage_id TEXT, user_id TEXT, channel TEXT);
            INSERT INTO transcript_sessions VALUES ('s','chat','local','console');
            CREATE TABLE transcript_turns(session_id TEXT, turn_seq INTEGER, turn_id TEXT, status TEXT,
                created_at TEXT, finished_at TEXT);
            INSERT INTO transcript_turns VALUES ('s',1,'turn','completed',$time,$time);
            CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
            CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER,
                role TEXT, payload_json TEXT, superseded_at TEXT, created_at TEXT);
            CREATE VIEW transcript_message_payloads AS SELECT * FROM transcript_messages;
            """;
        command.Parameters.AddWithValue("$time", Time);
        command.ExecuteNonQuery();
    }

    private static object Data(object data) =>
        new { type = "data", data, delta = false, index = (int?)null, msg_id = (string?)null, @object = "content", status = (string?)null };

    private static object Output(string text, string state = "running") =>
        Data(new { call_id = "paper-2027", name = "grep", output = text, state });

    private string Add(string id, object[] content, string type = "plugin_call_output", string role = "assistant",
        string status = "completed", string? payloadRole = null)
    {
        // A single AgentScope assistant message can yield several public IDs.
        var metadata = new
        {
            original_id = "78d69a2e36764aa6b136896c76d4ffde", original_name = "a",
            metadata = new { }, timestamp = Time, finished_at = (string?)null
        };
        var json = JsonSerializer.Serialize(new { id, metadata, role = payloadRole ?? role, status, type, content });
        using var command = _db.CreateCommand();
        command.CommandText = "INSERT INTO transcript_messages VALUES ('s','turn',$id,$ordinal,$role,$json,NULL,$time)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$ordinal", _ids.Count);
        command.Parameters.AddWithValue("$role", role);
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$time", Time);
        command.ExecuteNonQuery();
        _ids.Add(id);
        return json;
    }

    private IReadOnlyList<ChatMessage> Import()
    {
        var before = ImportTests.SourceBytes(_db.DataSource);
        Assert.Equal(new ImportResult(1, _ids.Count, 0), _store.ImportUpstream(_source, "native"));
        Assert.Equal(new ImportResult(0, 0, 1), _store.ImportUpstream(_source, "native"));
        Assert.Equal(before, ImportTests.SourceBytes(_db.DataSource));
        var messages = _store.History("chat");
        Assert.Equal(_ids, messages.Select(m => m.Id));
        return messages;
    }

    [Fact]
    public void SplitAssistantResultKeepsPublicIdsOrderAndExactUnicodeText()
    {
        Add("request", [new { type = "text", text = "Check the blue paper receipt." }], "message", "user");
        Add("opening", [new { type = "text", text = "calling a tool" }], "message");
        Add("call", [Data(new { arguments = "{}", call_id = "paper-2027", name = "grep" })], "plugin_call");
        Add("result", [Output(Wrapped)]);
        Add("answer", [new { type = "text", text = "Blue paper is confirmed." }], "message");

        var messages = Import();
        Assert.Equal([Role.User, Role.Assistant, Role.Assistant, Role.Tool, Role.Assistant], messages.Select(m => m.Role));
        var call = Assert.Single(messages[2].ToolCalls!);
        Assert.Equal(new ToolCall("paper-2027", "grep", "{}"), call);
        var result = messages[3];
        Assert.Equal("Archive receipt\r\nLINDEN-33BD06F4\r\n用紙", result.Text);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal("grep", result.ToolName);
        Assert.Null(result.ToolCalls);
        Assert.False(result.IsError);
        Assert.False(result.IsPartial);
        Assert.Equal("Blue paper is confirmed.", messages[4].Text);
    }

    [Fact]
    public void JoinsOnlyTextBlocksOnceAndKeepsExplicitToolResults()
    {
        var text = JsonSerializer.Serialize(new[]
        {
            new { type = "text", text = "  first\r\n", id = "part-1", created_at = Time, finished_at = Time },
            new { type = "text", text = "", id = "part-2", created_at = Time, finished_at = Time },
            new { type = "text", text = Wrapped, id = "part-3", created_at = Time, finished_at = Time }
        });
        Add("function", [Output(text, "success")], "function_call_output");
        Add("mcp", [Output("ordinary text \r\n", "success")], "mcp_tool_call_output");
        Add("runtime", [Data(new { run_id = "run", call_id = "c", name = "grep", output = "real text" })], role: "tool");

        var messages = Import();
        Assert.All(messages, m => Assert.Equal(Role.Tool, m.Role));
        Assert.Equal("  first\r\n\n" + Wrapped, messages[0].Text);
        Assert.Equal("ordinary text \r\n", messages[1].Text);
        Assert.Equal("real text", messages[2].Text);
    }

    [Fact]
    public void ToolStatesAreDistinctFromEnvelopeCompletionAndTheResultBody()
    {
        string[] failures = ["error", "failed", "cancelled", "denied", "interrupted"];
        foreach (var state in failures) Add(state, [Output("result", state)]);
        Add("flag", [Data(new { call_id = "id", name = "grep", output = "", is_error = true })]);
        Add("failed-envelope", [Output("result")], status: "failed");
        Add("progress", [Output("error")], status: "in_progress");
        Add("ok", [Output("""{"state":"error","is_error":true}""", "success")]);

        var messages = Import();
        Assert.All(messages, m => Assert.Equal(Role.Tool, m.Role));
        Assert.All(messages.Take(failures.Length + 2), m => Assert.True(m.IsError));
        Assert.False(messages[^2].IsError);
        Assert.True(messages[^2].IsPartial);
        Assert.False(messages[^1].IsError);
        Assert.False(messages[^1].IsPartial);
    }

    [Fact]
    public void PreservesAmbiguousJsonAndExtraMetadataVerbatim()
    {
        string[] opaque =
        [
            "", "[]", "[not json]", """{"text":"ordinary JSON"}""", """[{"type":"text","text":"plain"}]""",
            Wrapped.Replace("null", "42"), Wrapped.Replace("Archive receipt", @"\uD800"),
            Wrapped.Replace("2027-01-01", "invalid"), Wrapped.Replace("\"id\":", "\"id\": \"other\", \"id\":"),
            Wrapped.Replace("\"text\":", "\"metadata\": {\"hint\":\"keep me\"}, \"text\":"),
            Wrapped.Replace("\"text\":", "\"source\": \"keep this\", \"text\":"),
            Wrapped.Replace("\"text\":", "\"text\": false, \"unexpected\":"),
            Wrapped[..^1] + """,{"type":"data","source":{"url":"file:///inert"}}]""",
            Wrapped[..^1] + ",123]", Wrapped + " trailing data", "   " + Wrapped
        ];
        for (int i = 0; i < opaque.Length; i++) Add($"result-{i}", [Output(opaque[i])]);

        var messages = Import();
        Assert.All(messages, m =>
        {
            Assert.Equal(Role.Tool, m.Role);
            Assert.Null(m.Attachments);
        });
        Assert.Equal(opaque, messages.Select(m => m.Text));
    }

    [Fact]
    public void RejectedAssistantEnvelopesKeepAllFieldsWithoutInferringTools()
    {
        var duplicate = JsonElement.Parse("""{"call_id":"c","name":"grep","output":"first","output":"second"}""");
        string[] expected =
        [
            Add("missing", [Data(new { name = "grep", output = Wrapped })]),
            Add("empty", [Data(new { call_id = "  ", name = "grep", output = Wrapped })]),
            Add("control", [Data(new { call_id = "c", name = "x\ny", output = Wrapped })]),
            Add("number", [Data(new { call_id = 1, name = "grep", output = Wrapped })]),
            Add("extra", [Data(new { call_id = "c", name = "grep", output = Wrapped, metadata = new { value = 2 } })]),
            Add("unknown-state", [Output("x", "maybe")]),
            Add("contradiction", [Data(new { call_id = "c", name = "grep", output = "x", state = "success", is_error = true })]),
            Add("object", [Data(new { call_id = "c", name = "grep", output = new { text = "ordinary" } })]),
            Add("duplicate", [Data(duplicate)]),
            Add("multiple", [Output("first"), Output("second")]),
            Add("mixed", [Output(Wrapped), new { type = "text", text = "another block" }]),
            Add("conflict", [Output(Wrapped)], payloadRole: "user")
        ];

        var messages = Import();
        Assert.Equal(expected, messages.Select(m => m.Text));
        Assert.All(messages, m =>
        {
            Assert.Equal(Role.Assistant, m.Role);
            Assert.Null(m.ToolCallId);
            Assert.Null(m.ToolName);
            Assert.Null(m.ToolCalls);
        });
    }

    [Fact]
    public void NeverConvertsUserEnvelopesOrOrdinaryText()
    {
        Add("user", [Output(Wrapped, "error")], role: "user");
        Add("conflict", [Output(Wrapped, "error")], role: "user", payloadRole: "assistant");
        Add("ordinary", [new { type = "text", text = Wrapped }], "message");
        var messages = Import();
        Assert.Equal([Role.User, Role.User, Role.Assistant], messages.Select(m => m.Role));
        Assert.All(messages, m =>
        {
            Assert.Equal(Wrapped, m.Text);
            Assert.False(m.IsError);
        });
    }

    public void Dispose()
    {
        _db.Dispose();
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
