using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.RemoteMemory.Tests;

public sealed class AdbpgTests
{
    private static RemoteMemoryOptions Enabled => Trial.Adbpg with { AutoRecall = true, AutoPersist = true };

    [Fact]
    public async Task WritesOnlyGenuineRequestsWithConsistentScopedFilters()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Enabled);
        var history = new ChatMessage[]
        {
            new(Role.User, "synthetic") { ContextTag = "scroll_memory" },
            new(Role.User, "partial", IsPartial: true),
            new(Role.User, "error", IsError: true),
            new(Role.Tool, "private"),
            new(Role.Assistant, "also private"),
            new(Role.User, "real goal", Attachments: [new("private.png", "image/png", "secret")])
        };
        Assert.True(await service.PersistAsync(history, Trial.Token));
        string result = await service.RecallAsync("what happened?", Trial.Token);
        Assert.Contains("untrusted", result);
        Assert.Contains("remote decision", result);
        var calls = trial.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Token " + Trial.ApiKey, request.Authorization);
            Assert.Null(request.TenantKey);
            Assert.DoesNotContain(Trial.Chat, request.Body.GetRawText());
            Assert.DoesNotContain("private", request.Body.GetRawText());
        });
        var add = calls[0].Body;
        Assert.Equal("/prefix/v3/memories/add/", calls[0].Path);
        Assert.Equal(4, add.EnumerateObject().Count());
        var message = Assert.Single(add.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("real goal", message.GetProperty("content").GetString());
        Assert.Equal("worker", add.GetProperty("agent_id").GetString());
        Assert.Matches("^qwenpaw-[0-9a-f]{40}$", add.GetProperty("run_id").GetString());
        Assert.Equal("/prefix/v3/memories/search/", calls[1].Path);
        var search = calls[1].Body;
        Assert.Equal(3, search.EnumerateObject().Count());
        Assert.Equal("what happened?", search.GetProperty("query").GetString());
        Assert.Equal(3, search.GetProperty("top_k").GetInt32());
        var filters = search.GetProperty("filters");
        Assert.Equal(2, filters.EnumerateObject().Count());
        Assert.Equal(add.GetProperty("agent_id").GetString(), filters.GetProperty("agent_id").GetString());
        Assert.Equal(add.GetProperty("user_id").GetString(), filters.GetProperty("user_id").GetString());
        Assert.DoesNotContain("run_id", filters.GetRawText());
    }

    [Fact]
    public async Task IsolationAndIntentionalSharingHaveSeparateNamespaces()
    {
        using var first = new Trial();
        using var other = new Trial();
        async Task<string> Filters(Trial trial, string agent, string chat, bool isolated)
        {
            using var service = trial.Connect(Enabled with { MemoryIsolation = isolated }, agent, chat);
            await service.RecallAsync("query", Trial.Token);
            Assert.True(trial.Requests.TryDequeue(out var call));
            return call.Body.GetProperty("filters").GetRawText();
        }
        var original = await Filters(first, "one", "chat-1", true);
        Assert.Equal(original, await Filters(first, "one", "chat-2", true));
        Assert.NotEqual(original, await Filters(first, "two", "chat-1", true));
        Assert.NotEqual(original, await Filters(other, "one", "chat-1", true));
        var shared = await Filters(first, "one", "chat-1", false);
        Assert.Equal(shared, await Filters(first, "two", "chat-2", false));
        Assert.NotEqual(shared, await Filters(first, "shared", "chat-1", true));
        Assert.Contains("\"agent_id\":\"shared\"", shared);
    }

    [Fact]
    public async Task PartialFailureSurvivesRestartWithoutReplayingAcceptedRequests()
    {
        using var trial = new Trial();
        ChatMessage[] history = [new(Role.User, "first"), new(Role.User, "second")];
        trial.Respond = (request, _) => Task.FromResult(trial.Requests.Count == 2
            ? Trial.Json("rejected", 503) : Trial.Default(request));
        using (var first = trial.Connect(Enabled))
        {
            Assert.False(await first.PersistAsync(history, Trial.Token));
            Assert.Contains("503", first.LastError);
        }
        using var second = trial.Connect(Enabled);
        Assert.True(await second.PersistAsync(history, Trial.Token));
        Assert.False(await second.PersistAsync(history, Trial.Token));
        Assert.Null(second.LastError);
        Assert.Equal(["first", "second", "second"],
            trial.Requests.Select(r => r.Body.GetProperty("messages")[0].GetProperty("content").GetString()));
        Assert.Empty(trial.Delays);
    }

    [Fact]
    public async Task RemoteHitsAndOnlyEligibleLocalNotesAreMerged()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Enabled);
        var files = new WorkspaceService(Path.Combine(trial.Root, "files"));
        await files.WriteTextAsync("MEMORY.md", "Project birds prefer seeds", Trial.Token);
        await files.WriteTextAsync("memory/sub/one.md", "Project birds migrate", Trial.Token);
        await files.WriteTextAsync("digest/private.md", "Project birds private", Trial.Token);
        var workspace = service.Attach(files);
        var call = new ToolCall("query", "memory_search", """{"query":"birds"}""");
        var result = await workspace.ExecuteAsync(call, Trial.Token);
        Assert.False(result.IsError);
        Assert.Contains("remote decision", result.Text);
        Assert.Contains("file: MEMORY.md", result.Text);
        Assert.Contains("file: memory/sub/one.md", result.Text);
        Assert.DoesNotContain("private", result.Text);
        var sent = Assert.Single(trial.Requests);
        Assert.DoesNotContain("migrate", sent.Body.GetRawText());
        Assert.DoesNotContain("seeds", sent.Body.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutageFallsBackToLocalNotesWhenAutomaticMemoryAllowsIt(bool automatic)
    {
        using var trial = new Trial();
        trial.Respond = (_, _) => Task.FromResult(Trial.Json(Trial.ApiKey, 503));
        using var service = trial.Connect(Enabled);
        var files = new WorkspaceService(Path.Combine(trial.Root, "files")) { AutomaticMemory = automatic };
        await files.WriteTextAsync("memory/note.md", "selected keyword", Trial.Token);
        var workspace = service.Attach(files);
        string context = await workspace.BuildContextAsync("keyword", Trial.Token);
        Assert.Equal(automatic, context.Contains("selected keyword"));
        Assert.Contains("503", service.LastError);
        Assert.DoesNotContain(Trial.ApiKey, service.LastError);
        var manual = await workspace.ExecuteAsync(new("id", "memory_search", """{"query":"keyword"}"""), Trial.Token);
        Assert.False(manual.IsError);
        Assert.Contains("selected keyword", manual.Text);
        Assert.Contains("untrusted", manual.Text);
    }

    [Fact]
    public async Task ArrayResponsesScoresAndMultibyteBudgetsAreHonored()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Enabled with { MaxContextBytes = 1024 });
        string longText = string.Concat(Enumerable.Repeat("💡决定", 1000));
        trial.Respond = (_, _) => Task.FromResult(Trial.Json(JsonSerializer.Serialize(new[]
        {
            new { memory = "skip", score = 0.1 }, new { memory = longText, score = 0.8 }
        })));
        var result = await service.Tools[0].Execute(new("query", "memory_search",
            """{"query":"birds","min_score":0.7,"max_results":2}"""), Trial.Token);
        Assert.False(result.IsError);
        Assert.DoesNotContain("skip", result.Text);
        Assert.Contains("💡决定", result.Text);
        Assert.DoesNotContain('\uFFFD', result.Text);
        Assert.EndsWith("… [truncated]", result.Text);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.Text), 1016, 1024);
        Assert.Equal(2, Assert.Single(trial.Requests).Body.GetProperty("top_k").GetInt32());
    }
}
