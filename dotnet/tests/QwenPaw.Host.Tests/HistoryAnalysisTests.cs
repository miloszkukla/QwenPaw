using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Data;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed class HistoryAnalysisTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-history-analysis-");
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private readonly PawStore _store;
    private readonly RecallHistory _recall;
    private readonly HistoryAnalysis _queries;
    private readonly long _active;

    public HistoryAnalysisTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(ModelRouter.Codex);
        _store.SaveAgent(new("main", "Main", "", ModelRouter.Codex.Id));
        _store.SaveAgent(new("other", "Other", "", ModelRouter.Codex.Id));
        _store.SaveChat(_chat);
        _store.Append(_chat.Id, new(Role.User, "Report A"));
        _store.Append(_chat.Id, new(Role.Assistant, "result", Reasoning: "hidden"));
        _store.Append(_chat.Id, new(Role.Tool, new string('x', 8190) + "📄end", ToolCallId: "read",
            ToolName: "read_file", Attachments: [new("fixture", "text/plain", "cHJpdmF0ZQ==")]));
        _store.Append(_chat.Id, new(Role.Assistant, "unfinished", IsPartial: true));
        _store.Append(_chat.Id, new(Role.Assistant, "self-query", [new("self", HistoryAnalysis.Name, "{}")]));
        _store.Append(_chat.Id, new(Role.Tool, "self-output", ToolName: HistoryAnalysis.Name, ToolCallId: "self"));
        _store.Append(_chat.Id, new(Role.User, "new request"));
        _active = _store.Rows(_chat.Id).Last().Seq;
        _store.Append(_chat.Id, new(Role.Assistant, "active draft"));
        foreach (var chat in new[] { ChatSpec.Create("main", sessionId: "other-session"),
            ChatSpec.Create("main", userId: "another"), ChatSpec.Create("main", channel: "mqtt"),
            ChatSpec.Create("other") })
        {
            _store.SaveChat(chat);
            _store.Append(chat.Id, new(Role.User, chat.SessionId == "other-session" ? "Report B" : "private"));
        }
        _recall = new(_store, _chat, new(AllowCrossAgentRecall: true));
        _queries = new(_recall);
    }

    private static Task<ChatMessage> Run(HistoryAnalysis session, string sql, string? save = null, long? hi = null,
        string? scope = null, int rows = 50) => session.ExecuteAsync(new("test", HistoryAnalysis.Name,
        JsonSerializer.Serialize(new { sql, save_as = save, hi, session_id = scope, max_rows = rows })), Token);

    private static Task<ChatMessage> Inspect(HistoryAnalysis session, string args) =>
        session.ExecuteAsync(new("inspect", HistoryAnalysis.Name, args), Token);

    [Fact]
    public async Task SelectionExcludesTheActiveTurnOtherPrincipalsAndRecallEchoes()
    {
        var result = await Run(_queries, "SELECT seq, content FROM history WHERE clipped=0 ORDER BY seq");
        Assert.False(result.IsError, result.Text);
        Assert.Contains("Report A", result.Text);
        Assert.Contains("Report B", result.Text);
        foreach (var value in new[] { "private", "unfinished", "self-", "new request", "active draft", "hidden" })
            Assert.DoesNotContain(value, result.Text);
        var range = await Run(_queries, "SELECT content FROM history WHERE clipped=0", hi: _active);
        Assert.DoesNotContain("new request", range.Text);
        var scoped = await Run(_queries, "SELECT content FROM history", scope: "other-session");
        Assert.Contains("Report B", scoped.Text);
        Assert.DoesNotContain("Report A", scoped.Text);
        Assert.DoesNotContain("self-output", _recall.Read(new("search", Query: "self-output"), Token).Text);
        var display = _queries.ReadForDisplay("SELECT content FROM history WHERE clipped=0", includeCurrentTurn: true, token: Token);
        Assert.Contains("new request", display);
        Assert.DoesNotContain("self-output", display);
    }

    [Fact]
    public async Task LongEvidenceHasUnicodeSafePreviewsAndAnExactRecoveryPointer()
    {
        var result = await Run(_queries, "SELECT * FROM history WHERE clipped=1");
        Assert.False(result.IsError, result.Text);
        var row = JsonElement.Parse(result.Text).GetProperty("rows")[0];
        Assert.Equal(8190, row[5].GetString()!.Length);
        Assert.Equal(8197, row[6].GetInt32());
        Assert.Equal("read_file", row[8].GetString());
        Assert.Equal("read", row[9].GetString());
        Assert.DoesNotContain("cHJpdmF0ZQ", result.Text);
        var page = _recall.Read(new("recall_tool", ToolCallId: row[9].GetString(), Seq: row[0].GetInt64()), Token);
        Assert.Contains("📄end", page.Text);
    }

    [Fact]
    public async Task ScratchTablesAreExplicitAndLastExactlyOneBinding()
    {
        const string query = "SELECT role, count(*) AS n FROM history GROUP BY role";
        var first = await Run(_queries, query, "roles");
        Assert.False(first.IsError, first.Text);
        var second = await Run(_queries, "SELECT sum(n) AS total FROM roles");
        Assert.False(second.IsError, second.Text);
        Assert.Equal(4, JsonElement.Parse(second.Text).GetProperty("rows")[0][0].GetInt32());
        Assert.True((await Run(new(_recall), "SELECT * FROM roles")).IsError);
        Assert.True((await Run(_queries, query, "ROLES")).IsError);
        Assert.True((await Run(_queries, query, "history")).IsError);
        Assert.True((await Run(_queries, query, "bad-table")).IsError);
        Assert.True((await Run(_queries, query, "too_many", rows: 1)).IsError);
        Assert.True((await Run(_queries, "SELECT * FROM too_many")).IsError);
        Assert.Contains("\"truncated\":true", (await Run(_queries, query, rows: 1)).Text);
    }

    [Theory]
    [InlineData("""{"op":"tables","sql":"SELECT content FROM history"}""")]
    [InlineData("""{"op":"tables","op":"digest"}""")]
    [InlineData("""{"op":"schema","table":"history"}""")]
    [InlineData("""{"op":"schema","table":"sqlite_master"}""")]
    [InlineData("""{"op":"schema","table":"saved","offset":-1}""")]
    [InlineData("""{"op":"schema","table":"saved","offset":1}""")]
    [InlineData("""{"op":"digest","save_as":"extra"}""")]
    [InlineData("""{"op":"digest","table":"saved"}""")]
    [InlineData("""{"op":"other"}""")]
    public async Task InspectionRejectsUnsupportedFieldsAndCannotModifyScratch(string args)
    {
        Assert.False((await Run(_queries, "SELECT seq FROM history", "saved")).IsError);
        Assert.True((await Inspect(_queries, args)).IsError);
        Assert.Equal("""{"tables":["saved"]}""", (await Inspect(_queries, """{"op":"tables"}""")).Text);
    }

    [Fact]
    public async Task InspectionShowsOnlyThisTurnsOrderedScratchMetadata()
    {
        const string tables = """{"op":"tables"}""";
        const string digest = """{"op":"digest"}""";
        Assert.False((await Run(_queries, "SELECT seq, content FROM history WHERE role='user'", "z_messages")).IsError);
        Assert.False((await Run(_queries, "SELECT seq FROM z_messages WHERE 1=0", "empty")).IsError);
        Assert.Equal("""{"tables":["empty","z_messages"]}""", (await Inspect(_queries, tables)).Text);
        var result = await Inspect(_queries, digest);
        Assert.False(result.IsError, result.Text);
        Assert.DoesNotContain("Report", result.Text);
        var summary = JsonElement.Parse(result.Text);
        Assert.False(summary.GetProperty("truncated").GetBoolean());
        var list = summary.GetProperty("tables");
        Assert.Equal("empty", list[0].GetProperty("name").GetString());
        Assert.Equal(0, list[0].GetProperty("rows").GetInt32());
        Assert.Equal("z_messages", list[1].GetProperty("name").GetString());
        Assert.Equal(2, list[1].GetProperty("rows").GetInt32());
        Assert.Equal("content", list[1].GetProperty("columns")[1].GetString());
        Assert.Equal("""{"tables":[]}""", (await Inspect(new(_recall), tables)).Text);
        Assert.True((await Inspect(new(new(_store, _chat with { Channel = "slack" }, new())), tables)).IsError);
        _store.DeleteChat(_chat.Id);
        var missing = await Inspect(_queries, digest);
        Assert.True(missing.IsError);
        Assert.DoesNotContain("z_messages", missing.Text);
    }

    [Fact]
    public async Task WideSchemasPageByColumnAndTheDigestRetainsCounts()
    {
        var small = new HistoryAnalysis(_recall, 512);
        var names = Enumerable.Range(1, 21).Select(n => $"value{n}").ToArray();
        string sql = "SELECT " + string.Join(", ", names.Select(n => "seq AS " + n)) + " FROM history LIMIT 1";
        foreach (var table in new[] { "red", "green", "blue", "orange" })
            Assert.False((await Run(small, sql, table)).IsError);
        var digest = await Inspect(small, """{"op":"digest"}""");
        Assert.False(digest.IsError, digest.Text);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(digest.Text), 1, 512);
        var index = JsonElement.Parse(digest.Text);
        Assert.True(index.GetProperty("truncated").GetBoolean());
        Assert.Equal(4, index.GetProperty("tables").GetArrayLength());
        Assert.Equal(1, index.GetProperty("tables")[0].GetProperty("rows").GetInt32());
        var seen = new List<string?>();
        while (true)
        {
            var result = await Inspect(small, JsonSerializer.Serialize(new { op = "schema", table = "RED", offset = seen.Count }));
            Assert.False(result.IsError, result.Text);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(result.Text), 1, 512);
            var page = JsonElement.Parse(result.Text);
            var columns = page.GetProperty("columns");
            Assert.InRange(columns.GetArrayLength(), 1, names.Length - seen.Count);
            foreach (var column in columns.EnumerateArray())
            {
                seen.Add(column.GetProperty("name").GetString());
                Assert.Equal("", column.GetProperty("type").GetString());
                Assert.False(column.GetProperty("pk").GetBoolean());
                Assert.False(column.GetProperty("notnull").GetBoolean());
            }
            var next = page.GetProperty("next_offset");
            if (next.ValueKind == JsonValueKind.Null) break;
            Assert.Equal(seen.Count, next.GetInt32());
        }
        Assert.Equal(names, seen);
    }

    [Fact]
    public async Task UnusableColumnsOrWideRowsCannotPoisonLaterProjections()
    {
        Assert.True((await Run(_queries, "SELECT seq AS \" leading space\" FROM history", "bad")).IsError);
        var wide = string.Join(',', Enumerable.Range(1, 8).Select(i => "content AS value" + i));
        Assert.True((await Run(_queries, $"SELECT {wide} FROM history WHERE clipped=1", "bad_row")).IsError);
        Assert.Equal("""{"tables":[]}""", (await Inspect(_queries, """{"op":"tables"}""")).Text);
        Assert.False((await Run(_queries, "SELECT seq FROM history", "bad")).IsError);
        Assert.False((await Run(_queries, "SELECT count(*) FROM bad")).IsError);
    }

    [Fact]
    public async Task ACompleteResultCannotSaveAnAliasThatDoesNotFitAColumnPage()
    {
        var small = new HistoryAnalysis(_recall, 512);
        var alias = new string('界', 66);
        string sql = $"SELECT seq AS \"{alias}\" FROM history LIMIT 1";
        const string table = "one_two_three_four_five_six";
        Assert.False((await Run(small, sql)).IsError);
        var save = await Run(small, sql, table);
        Assert.True(save.IsError);
        Assert.Contains("shorter aliases", save.Text);
        Assert.Equal("""{"tables":[]}""", (await Inspect(small, """{"op":"tables"}""")).Text);
    }

    [Theory]
    [InlineData("DELETE FROM history")]
    [InlineData("SELECT * FROM history; DELETE FROM history")]
    [InlineData("SELECT * FROM sqlite_schema")]
    [InlineData("SELECT sql FROM sqlite_master")]
    [InlineData("SELECT * FROM messages")]
    [InlineData("PRAGMA database_list")]
    [InlineData("ATTACH ':memory:' AS other")]
    [InlineData("SELECT readfile('dummy') FROM history")]
    [InlineData("SELECT * FROM pragma_table_info('history')")]
    [InlineData("SELECT ? FROM history")]
    public async Task UnsupportedSqlCannotChangeHistoryOrLoadExternalContent(string sql)
    {
        var before = _store.Rows(_chat.Id);
        var result = await Run(_queries, sql);
        Assert.True(result.IsError);
        Assert.StartsWith("RECALL FAILED", result.Text);
        Assert.Equal(before.Select(r => r.Message.Id), _store.Rows(_chat.Id).Select(r => r.Message.Id));
    }

    [Fact]
    public async Task ResultBudgetCancellationAndRemoteDenialAreExplicit()
    {
        var small = new HistoryAnalysis(_recall, 512);
        var page = await Run(small, "SELECT content FROM history WHERE clipped=1");
        Assert.True(page.IsError);
        Assert.Contains("substr", page.Text);
        var shortPage = await Run(small, "SELECT substr(content,1,20) FROM history WHERE clipped=1");
        Assert.False(shortPage.IsError, shortPage.Text);
        var remote = new HistoryAnalysis(new(_store, _chat with { Channel = "slack" }, new()));
        Assert.True((await Run(remote, "SELECT * FROM history")).IsError);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _queries.ExecuteAsync(
            new("test", HistoryAnalysis.Name, "{}"), stop.Token));
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }
}
