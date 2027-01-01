using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class AgentStatsTests
{
    private void Insert(string sql, string chatId, string id, string payload)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$chat", chatId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    private void RawMessage(ChatSpec chat, string id, string fields)
    {
        var payload = "{\"Id\":\"" + id + "\"," + fields + "}";
        Insert("INSERT INTO messages(chat_id, message_id, payload) VALUES ($chat, $id, $payload)", chat.Id, id, payload);
    }

    [Fact]
    public async Task EightMiBAttachmentCannotHideOrInventRequestsOrLeakIntoTheReport()
    {
        var chat = Chat(Start);
        Insert("""
            INSERT INTO messages(chat_id, message_id, payload) VALUES ($chat, $id,
                '{"Id":"large","Attachments":[{"DataBase64":"' || hex(zeroblob(4194304)) ||
                '","Name":"PRIVATE_FIXTURE","MediaType":"image/png","ToolCalls":[{"Id":"x","Name":"a","Arguments":"{}"}]}],' ||
                $payload || '}')
            """, chat.Id, "large", """
            "Role":"Assistant","ToolCalls":[{"Id":"tool","Name":"PRIVATE_FIXTURE","Arguments":"{}"}],
            "CreatedAt":"2032-02-28T01:00:00+01:00"
            """);
        var result = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(Empty with { Chats = 1, ActiveSessions = 1, AssistantMessages = 1, ToolCalls = 1 }, result.Totals);
        Assert.Equal(result.Totals, result.Daily[0].Totals);
        Assert.DoesNotContain(Secret, System.Text.Json.JsonSerializer.Serialize(result));
        Assert.Equal(1, Assert.Single(await _store.OverallAgentActivityAsync(First, First, Token)).ToolCalls);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16383)]
    public async Task EscapesAndLongStringBoundariesDoNotAlterStructuralCounts(int shift)
    {
        var chat = Chat(Start);
        const string prefix = "{\"Id\":\"edge\",\"Text\":\"";
        string text = new string('x', 16384 - prefix.Length + shift) + "\\\"\\\\\\u0041";
        string arguments = new string('z', 65000) + "\\\\";
        string source = prefix + text + "\",\"Role\":\"assistant\",\"CreatedAt\":\"2032-02-28\"," +
            "\"ToolCalls\":[{\"Id\":\"1\",\"Name\":\"a\",\"Arguments\":\"" + arguments + "\"}," +
            """{"Id":"2","Name":"b","Arguments":"{}"}]}""";
        Insert("INSERT INTO messages(chat_id, message_id, payload) VALUES ($chat, $id, $payload)", chat.Id, "edge", source);
        var stats = await _store.AgentStatsAsync("main", First, First, Token);
        Assert.Equal(2, stats.Totals.ToolCalls);
        Assert.Equal(1, stats.Totals.AssistantMessages);
    }

    [Fact]
    public async Task InvalidMessagesAndNonRequestShapesAreIgnoredWithoutGuessingFromUserText()
    {
        var chat = Chat(Start);
        RawMessage(chat, "bad-date", "\"Role\":\"User\",\"CreatedAt\":\"2032-02-31T12:00:00Z\"");
        RawMessage(chat, "unknown", "\"Role\":\"example\",\"CreatedAt\":\"2032-02-28T09:00:00Z\"");
        RawMessage(chat, "missing", "\"Role\":\"assistant\",\"ToolCalls\":[{}]");
        RawMessage(chat, "duplicate-role", """
            "Role":"User","R\u006fle":"Assistant","CreatedAt":"2032-02-28T15:00:00Z"
            """);
        RawMessage(chat, "duplicate-calls", """
            "Role":"Assistant","CreatedAt":"2032-02-28T15:00:00Z",
            "ToolCalls":[],"ToolCalls":[{"Id":"x","Name":"x","Arguments":"{}"}]
            """);
        RawMessage(chat, "nested", """
            "Role":"User","CreatedAt":"2032-02-28 15:00:00",
            "Metadata":{"Role":"Assistant","ToolCalls":[{"Id":"x","Name":"read","Arguments":"{}"}]},
            "Text":"{\"Role\":\"Assistant\",\"ToolCalls\":[{\"Id\":\"x\",\"Name\":\"read\",\"Arguments\":\"{}\"}]}"
            """);
        RawMessage(chat, "not-array", """
            "Role":"Assistant","CreatedAt":"2032-02-28T04:30:00Z","ToolCalls":{"Id":"a","Name":"b","Arguments":"{}"}
            """);
        RawMessage(chat, "mixed", """
            "Role":"Assistant","CreatedAt":"2032-02-27T23:59:59.600-01:00",
            "ToolCalls":[null,7,"junk",{},[{"Id":"nested","Name":"x","Arguments":"{}"}],
                         {"Id":"no-name","Arguments":"{}"},{"Name":"no-id","Arguments":"{}"},
                         {"Id":"no-arguments","Name":"x"},{"Id":" ","Name":"empty","Arguments":"{}"},
                         {"Id":"object","Name":"x","Arguments":{"Id":"false","Name":"false","Arguments":"{}"}},
                         {"Id":"ambiguous","Name":"first","Name":"second","Arguments":"{}"},
                         {"Id":"actual","Name":"authorized-request","Arguments":"{}"}]
            """);
        Insert("""
            PRAGMA ignore_check_constraints = ON;
            INSERT INTO messages(chat_id, message_id, payload) VALUES ($chat, $id, $payload)
            """, chat.Id, "damaged", "{\"Role\":\"User\",\"CreatedAt\":\"2032-02-28\"");
        var result = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(Empty with { Chats = 1, ActiveSessions = 1, UserMessages = 1, AssistantMessages = 2,
            ToolCalls = 1 }, result.Totals);
        Assert.Equal(new AgentChannelStats("console", 1, 1, 2), Assert.Single(result.Channels));
    }

    [Fact]
    public async Task CorruptCountersAndSliceShapesCannotDoubleChargeAValidSlice()
    {
        var chat = Chat(Start);
        const string insert = """
            INSERT INTO runs(id, payload) VALUES ($id, json_patch(json_object('Id', $id, 'ChatId', $chat,
                'StartedAt', '2032-02-28T00:00:00Z', 'State', 'Completed'), $payload))
            """;
        Insert(insert, chat.Id, "mixed", """
            {"Usage":{"InputTokens":9999,"OutputTokens":9999},"UsageSlices":[
              null, "legacy", 7, {}, {"Usage":{"InputTokens":3,"OutputTokens":4,"CachedTokens":1}},
              {"Usage":{"InputTokens":100},"RecordedAt":"not a date"},
              {"Usage":{"InputTokens":-100,"OutputTokens":2.5,"CachedTokens":true}},
              {"Usage":{"InputTokens":"123","OutputTokens":99999999999999999999999,"CachedTokens":-5}},
              {"Usage":{"InputTokens":4,"CachedTokens":7},"RecordedAt":"2032-03-01T04:00:00+10:00"}
            ]}
            """);
        Insert(insert, chat.Id, "legacy", """{"Usage":{"InputTokens":1,"OutputTokens":2},"UsageSlices":[]}""");
        Insert(insert, chat.Id, "no-usage", """{"Usage":{},"UsageSlices":{}}""");
        var stats = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(3, stats.Totals.ModelCalls);
        Assert.Equal(8, stats.Totals.InputTokens);
        Assert.Equal(6, stats.Totals.OutputTokens);
        Assert.Equal(8, stats.Totals.CachedTokens);
        Assert.Equal(2, stats.Daily[0].Totals.ModelCalls);
        Assert.Equal(1, stats.Daily[1].Totals.ModelCalls);
        Assert.Equal(Empty, stats.Daily[2].Totals);
    }
}
