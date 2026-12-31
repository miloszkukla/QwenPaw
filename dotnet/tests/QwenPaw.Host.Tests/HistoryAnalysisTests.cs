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
