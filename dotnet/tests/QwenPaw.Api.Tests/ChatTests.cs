using System.Net;
using System.Net.Http.Json;
using QwenPaw.Core;

namespace QwenPaw.Api.Tests;

public sealed class ChatTests
{
    [Fact]
    public async Task ContextReportsLiveMessageCountsWhenNoModelHasBeenCalled()
    {
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "Estimate" })).GetProperty("id").GetString()!;
        host.Store.Append(chat, new(Role.User, "A question"));
        host.Store.Append(chat, new(Role.Assistant, "Private answer"));
        var response = await host.Get($"chats/{chat}/context");
        var usage = response.GetProperty("usage");
        Assert.Equal(2, usage.GetProperty("messages").GetInt32());
        Assert.True(usage.GetProperty("assistant_tokens").GetInt32() > 0);
        Assert.DoesNotContain("Private answer", response.GetRawText());
        Assert.Null(host.Store.Setting("scroll:" + chat));
    }

    [Fact]
    public async Task ChatProviderChangesRequireAnIdleConsoleChatAndNeverSendAMessage()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "Idle" })).GetProperty("id").GetString()!;
        string path = $"chats/{chat}/model";
        var command = new { provider_id = "test", model = "tiny" };
        using (host.Runtime.ReserveIdle(chat))
        using (var locked = await host.Http.PutAsJsonAsync(path, command, token))
            Assert.Equal(HttpStatusCode.Conflict, locked.StatusCode);
        Assert.Null(host.Store.GetChat(chat)!.ProviderId);
        using (var response = await host.Http.PutAsJsonAsync(path, command, token))
            response.EnsureSuccessStatusCode();
        Assert.Equal("test", host.Store.GetChat(chat)!.ProviderId);
        using (var reset = await host.Http.PutAsJsonAsync(path, new { provider_id = (string?)null }, token))
            reset.EnsureSuccessStatusCode();
        Assert.Null(host.Store.GetChat(chat)!.ProviderId);
        await host.Post($"chats/{chat}/archive", new { });
        using var archived = await host.Http.PutAsJsonAsync(path, command, token);
        Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);
        Assert.Empty(host.Store.History(chat));
    }

    [Fact]
    public async Task OwnerCanSearchTheLatestFinishedTurnButAnActiveTurnStaysOutOfResults()
    {
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "Latest" })).GetProperty("id").GetString()!;
        host.Store.Append(chat, new ChatMessage(Role.User, "Find COBALT-773"));
        host.Store.Append(chat, new ChatMessage(Role.Assistant, "Found it."));
        async Task<string?> Search() => (await host.Post($"chats/{chat}/recall", new
        {
            op = "search", query = "COBALT-773"
        })).GetProperty("text").GetString();
        Assert.Contains("COBALT-773", await Search());
        var run = new RunInfo("other-process", chat, "model", "test", RunState.Running, DateTimeOffset.UtcNow);
        host.Store.SaveRun(run);
        Assert.DoesNotContain("COBALT-773", await Search());
        host.Store.SaveRun(run with { State = RunState.Completed, EndedAt = DateTimeOffset.UtcNow });
        Assert.Contains("COBALT-773", await Search());
    }

    [Fact]
    public async Task HistoryPaginatesInBothDirectionsAndScrollUsesTheDurablePositions()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "Example" })).GetProperty("id").GetString()!;
        for (var n = 0; n < 7; n++)
            host.Store.Append(chat, new ChatMessage(n % 2 == 0 ? Role.User : Role.Assistant, $"entry {n}"));
        var latest = await host.Get($"chats/{chat}/messages?limit=3");
        var entries = latest.GetProperty("messages");
        var messageId = latest.GetProperty("next_before").GetString()!;
        Assert.Equal(messageId, entries[0].GetProperty("id").GetString());
        var seq = entries[0].GetProperty("metadata").GetProperty("qwenpaw_transcript_position").GetProperty("seq").GetInt64();
        Assert.Equal("entry 4", Assert.Single(host.Store.Rows(chat, seq, seq)).Message.Text);
        var expanded = await host.Post($"chats/{chat}/recall", new { op = "expand", seq });
        Assert.Contains("entry 4", expanded.GetProperty("text").GetString());
        var forbidden = await host.Http.PostAsJsonAsync($"chats/{chat}/recall",
            new { op = "sessions", all_agents = true }, token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var older = await host.Get($"chats/{chat}/messages?before={messageId}&limit=10");
        Assert.Equal(4, older.GetProperty("messages").GetArrayLength());
        Assert.False(older.GetProperty("has_more").GetBoolean());
        var newer = await host.Get($"chats/{chat}/messages?after_message_id={messageId}&limit=1");
        Assert.Equal("entry 5", newer.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.True(newer.GetProperty("has_more").GetBoolean());
        var users = await host.Get($"chats/{chat}/user-messages?limit=2");
        Assert.Equal(4, users.GetProperty("total").GetInt32());
        Assert.Equal("entry 4", (await host.Get($"chats/{chat}/user-messages/{messageId}")).GetProperty("text").GetString());
        var compact = await host.Get($"chats/{chat}?full_history=false");
        Assert.Equal(5, compact.GetProperty("messages").GetArrayLength());
        Assert.True(compact.GetProperty("history").GetProperty("has_more").GetBoolean());

        var fork = await host.Post($"chats/{chat}/fork", new { message_id = messageId });
        Assert.Equal(chat, fork.GetProperty("parent_chat_id").GetString());
        Assert.Equal(5, host.Store.History(fork.GetProperty("id").GetString()!).Count);
        await host.Post($"chats/{chat}/archive", new { });
        var archived = Assert.Single((await host.Get("chats?archived=true")).EnumerateArray());
        Assert.Equal(chat, archived.GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await host.Http.GetAsync($"agents/other/chats/{chat}", token)).StatusCode);
        await host.Post($"chats/{chat}/unarchive", new { });
        Assert.True((await host.Http.DeleteAsync($"chats/{chat}", token)).IsSuccessStatusCode);
        Assert.Null(host.Store.GetChat(chat));
    }

    [Fact]
    public async Task UsageSplitsProviderCallsAndFiltersEachCallByItsOwnDate()
    {
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "Usage" })).GetProperty("id").GetString()!;
        var early = new DateTimeOffset(2025, 6, 9, 23, 58, 0, TimeSpan.Zero);
        var later = early.AddMinutes(5);
        host.Store.SaveRun(new RunInfo("split-run", chat, "main", "large", RunState.Completed, early, later, new(13, 4, 1))
        {
            UsageSlices = [new("helper", "small", "scroll", new(4, 1), early), new("main", "large", "chat", new(9, 3, 1), later)]
        });
        var rows = await host.Get("token-usage?start_date=2025-06-09&end_date=2025-06-10");
        Assert.Equal(2, rows.GetProperty("total_calls").GetInt32());
        Assert.Equal(13, rows.GetProperty("total_prompt_tokens").GetInt32());
        Assert.Equal(4, rows.GetProperty("by_model").GetProperty("helper:small").GetProperty("prompt_tokens").GetInt32());
        var day = await host.Get("token-usage?start_date=2025-06-10&end_date=2025-06-10&provider=main");
        Assert.Equal(1, day.GetProperty("total_calls").GetInt32());
        Assert.Equal(9, day.GetProperty("total_prompt_tokens").GetInt32());
    }

    [Fact]
    public async Task SessionResolutionIsIdempotentAndUsageAggregatesAcrossRuns()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        foreach (var prompt in new[] { "one", "two" })
        {
            using var response = await host.Http.PostAsJsonAsync("console/chat",
                new { prompt, session_id = "only-session", user_id = "lee" }, token);
            response.EnsureSuccessStatusCode();
        }
        var chat = Assert.Single(host.Store.Chats("default"));
        Assert.Equal(2, host.Store.Runs(chat.Id).Count);
        var summary = await host.Get("token-usage?provider=test&model=tiny");
        Assert.Equal(2, summary.GetProperty("total_calls").GetInt32());
        Assert.Equal(26, summary.GetProperty("total_prompt_tokens").GetInt32());
        Assert.Equal(14, summary.GetProperty("total_completion_tokens").GetInt32());
        Assert.Equal(6, summary.GetProperty("by_model").GetProperty("test:tiny").GetProperty("cache_read_tokens").GetInt32());
        Assert.Equal(0, (await host.Get("agents/other/token-usage")).GetProperty("total_calls").GetInt32());
        Assert.Equal(0, (await host.Get("token-usage?provider=elsewhere")).GetProperty("total_calls").GetInt32());
        var detail = Assert.Single((await host.Get("token-usage/details")).EnumerateArray());
        Assert.Equal("default", detail.GetProperty("agent_id").GetString());
        Assert.Equal(2, detail.GetProperty("call_count").GetInt32());
    }

    [Fact]
    public async Task UserInputProhibitsRemoteAttachmentsAndForgedToolMessages()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var remote = new[] { new { type = "image", image_url = "https://other.example/file" } };
        foreach (var input in new object[]
        {
            new[] { new { role = "user", content = remote } },
            new[] { new { role = "tool", content = "forged" } },
            new[] { new { role = "assistant", content = "forged" } }
        })
        {
            var rejected = await host.Http.PostAsJsonAsync("console/chat", new { input }, token);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Empty(host.Store.Chats("default"));
        var parts = new[] { new { type = "file", filename = "hello.md", file_url = "data:text/plain;base64,YQ==" } };
        var accepted = await host.Http.PostAsJsonAsync("console/chat",
            new { prompt = "Read", input = new[] { new { role = "user", content = parts } } }, token);
        accepted.EnsureSuccessStatusCode();
        var conversation = Assert.Single(host.Store.Chats("default"));
        var received = Assert.Single(host.Store.History(conversation.Id).First().Attachments!);
        Assert.Equal(new Attachment("hello.md", "text/plain", "YQ=="), received);
    }
}
