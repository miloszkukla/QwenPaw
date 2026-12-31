using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.RemoteMemory.Tests;

public sealed class OpenVikingTests
{
    private static RemoteMemoryOptions Enabled => Trial.Viking with { AutoRecall = true, AutoPersist = true };
    private static RemoteMemoryOptions EveryTurn => Enabled with { CommitPolicy = OpenVikingCommitPolicy.EveryTurn };

    [Fact]
    public async Task UsesUpstreamSessionDerivationAndContextContract()
    {
        using var trial = new Trial();
        string state = Path.Combine(trial.Root, "plugin-state", "memory-openviking");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "installation-id"), new string('1', 32));
        using var service = trial.Connect(Enabled);
        string session = await service.ProbeAsync(Trial.Token);
        Assert.Equal("qwenpaw-5c6ee70c18ccde3bed354922f0b3651721b942a8", session);
        string result = await service.RecallAsync("what happened?", Trial.Token);
        Assert.Contains("untrusted", result);
        Assert.Contains("remote decision", result);
        var calls = trial.Requests.ToArray();
        Assert.Equal(["/prefix/health", "/prefix/api/v1/search/search"], calls.Select(c => c.Path));
        Assert.Equal(HttpMethod.Get, calls[0].Method);
        Assert.Equal(HttpMethod.Post, calls[1].Method);
        Assert.All(calls, request =>
        {
            Assert.Null(request.Authorization);
            Assert.Equal(Trial.ApiKey, request.TenantKey);
        });
        var body = calls[1].Body;
        Assert.Equal(7, body.EnumerateObject().Count());
        Assert.Equal(session, body.GetProperty("session_id").GetString());
        Assert.Equal("what happened?", body.GetProperty("query").GetString());
        Assert.Equal("memory", body.GetProperty("context_type").GetString());
        Assert.Equal("context", body.GetProperty("mode").GetString());
        Assert.Equal("off", body.GetProperty("query_expansion").GetString());
        Assert.Equal(3, body.GetProperty("limit").GetInt32());
        int notice = Encoding.UTF8.GetByteCount(result[..result.IndexOf("remote decision", StringComparison.Ordinal)]);
        Assert.Equal((2048 * 4 - notice) / 4, body.GetProperty("max_tokens").GetInt32());
        Assert.DoesNotContain(Trial.Chat, body.GetRawText());
        Assert.DoesNotContain(Trial.ApiKey, body.GetRawText());
    }

    [Fact]
    public async Task SessionChangesWithInstallationChatIdentityAndAgent()
    {
        using var first = new Trial();
        using var second = new Trial();
        async Task<string> Id(Trial trial, string agent = "worker", string chat = Trial.Chat, string user = "user")
        {
            trial.Respond = (_, _) => Task.FromResult(Trial.Health(user: user));
            using var service = trial.Connect(Enabled with { MemoryIsolation = false }, agent, chat);
            return await service.ProbeAsync(Trial.Token);
        }

        string original = await Id(first);
        Assert.Equal(original, await Id(first));
        Assert.NotEqual(original, await Id(second));
        Assert.NotEqual(original, await Id(first, agent: "other"));
        Assert.NotEqual(original, await Id(first, chat: "different"));
        Assert.NotEqual(original, await Id(first, user: "different"));
    }

    [Fact]
    public async Task IsolatedNamespaceCannotBeClaimedByAnotherAgentOrASecondKey()
    {
        using var trial = new Trial();
        using (var owner = trial.Connect(Enabled)) await owner.ProbeAsync(Trial.Token);
        using (var other = trial.Connect(Enabled, "other", key: "another-key"))
        {
            Assert.Empty(await other.RecallAsync("private", Trial.Token));
            Assert.Contains("already bound", other.LastError);
            Assert.False(await other.PersistAsync(Trial.Turn, Trial.Token));
            var result = await other.Tools[0].Execute(new("query", "memory_search", """{"query":"q"}"""), Trial.Token);
            Assert.True(result.IsError);
        }
        using var uninvited = trial.Connect(Enabled with { MemoryIsolation = false }, "other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => uninvited.ProbeAsync(Trial.Token));
        Assert.All(trial.Requests, r => Assert.Equal("/prefix/health", r.Path));
        using var ownerOptIn = trial.Connect(Enabled with { MemoryIsolation = false });
        await ownerOptIn.ProbeAsync(Trial.Token);
        Assert.Contains("remote decision", await uninvited.RecallAsync("shared", Trial.Token));
    }

    [Fact]
    public async Task AutoCommitAppendsVisibleMessagesAndRetainsAccurateTurnIds()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Enabled);
        ChatMessage[] history =
        [
            new(Role.User, "automatic recall") { ContextTag = "scroll_memory" },
            new(Role.Tool, "private"),
            new(Role.Assistant, "orphan"),
            Trial.Turn[0],
            new(Role.Assistant, "intermediate", [new("call", "read_file", "{}")]),
            new(Role.Assistant, "partial", IsPartial: true),
            new(Role.Assistant, "failure", IsError: true),
            Trial.Turn[1]
        ];
        Assert.True(await service.PersistAsync(history, Trial.Token));
        Assert.False(await service.PersistAsync(history, Trial.Token));
        var calls = trial.Requests.ToArray();
        string session = calls[1].Body.GetProperty("session_id").GetString()!;
        string path = "/prefix/api/v1/sessions/" + session + "/";
        Assert.Equal(["/prefix/health", "/prefix/api/v1/sessions", path + "config", path + "messages/batch"],
            calls.Select(c => c.Path));
        var policy = calls[1].Body.GetProperty("auto_commit_policy");
        Assert.Equal(20, policy.GetProperty("message_count_threshold").GetInt32());
        Assert.Equal(300, policy.GetProperty("idle_timeout_seconds").GetInt32());
        Assert.Equal(4, policy.GetProperty("keep_recent_count").GetInt32());
        Assert.Equal(60, policy.GetProperty("min_commit_interval_seconds").GetInt32());
        Assert.Equal(HttpMethod.Patch, calls[2].Method);
        Assert.Equal(policy.GetRawText(), calls[2].Body.GetProperty("auto_commit_policy").GetRawText());
        var messages = calls[3].Body.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["user", "assistant"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["goal", "visible answer"], messages.Select(m => m.GetProperty("content").GetString()));
        Assert.Equal(["user_query", "assistant_step"], messages.Select(m => m.GetProperty("message_kind").GetString()));
        Assert.Equal(["user-id", "assistant-id"],
            messages.Select(m => Assert.Single(m.GetProperty("source_message_ids").EnumerateArray()).GetString()));
        Assert.All(messages, m => Assert.Equal("user-id", m.GetProperty("turn_id").GetString()));
        Assert.DoesNotContain("private", calls[3].Body.GetRawText());
        Assert.DoesNotContain("reasoning", calls[3].Body.GetRawText());
        Assert.DoesNotContain(Trial.Chat, calls[3].Body.GetRawText());
    }

    [Fact]
    public async Task ExistingSessionIsPatchedAndExplicitCommitUsesNullPolicy()
    {
        using var trial = new Trial();
        trial.Respond = (request, _) => Task.FromResult(request.Path.EndsWith("/sessions", StringComparison.Ordinal)
            ? Trial.Json("already exists", 409) : Trial.Default(request));
        using var service = trial.Connect(EveryTurn);
        Assert.True(await service.PersistAsync(Trial.Turn, Trial.Token));
        var calls = trial.Requests.ToArray();
        Assert.Equal(JsonValueKind.Null, calls[1].Body.GetProperty("auto_commit_policy").ValueKind);
        Assert.Equal(JsonValueKind.Null, calls[2].Body.GetProperty("auto_commit_policy").ValueKind);
        Assert.EndsWith("/commit", calls[^1].Path);
        Assert.Equal(0, calls[^1].Body.GetProperty("keep_recent_count").GetInt32());
        Assert.Empty(trial.Delays);
    }

    [Fact]
    public async Task AcceptedAppendAndFailedCommitResumeWithoutReplayingTurn()
    {
        using var trial = new Trial();
        bool failing = true;
        trial.Respond = (request, _) => Task.FromResult(failing && request.Path.EndsWith("/commit", StringComparison.Ordinal)
            ? Trial.Json(Trial.ApiKey, 503) : Trial.Default(request));
        using (var service = trial.Connect(EveryTurn))
        {
            Assert.False(await service.PersistAsync(Trial.Turn, Trial.Token));
            Assert.Equal("OpenViking returned HTTP 503.", service.LastError);
        }
        Assert.Equal([1d, 2d], trial.Delays);
        failing = false;
        using var restarted = trial.Connect(EveryTurn);
        Assert.True(await restarted.PersistAsync(Trial.Turn, Trial.Token));
        Assert.False(await restarted.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Single(trial.Requests, r => r.Path.EndsWith("/messages/batch", StringComparison.Ordinal));
        Assert.Equal(4, trial.Requests.Count(r => r.Path.EndsWith("/commit", StringComparison.Ordinal)));
        string receipt = Assert.Single(Directory.GetFiles(trial.Root, "*.json", SearchOption.AllDirectories));
        string json = File.ReadAllText(receipt);
        Assert.DoesNotContain("user-id", json);
        Assert.DoesNotContain("visible answer", json);
        Assert.DoesNotContain(Trial.ApiKey, json);
        Assert.DoesNotContain(Trial.Chat, json);
    }

    [Fact]
    public async Task RetryAfterLostAppendResponseKeepsIdenticalSourceMessageIds()
    {
        using var trial = new Trial();
        int attempts = 0;
        trial.Respond = (request, _) =>
        {
            if (request.Path.EndsWith("/messages/batch", StringComparison.Ordinal) && attempts++ == 0)
                throw new HttpRequestException("ambiguous response");
            return Task.FromResult(Trial.Default(request));
        };
        using var service = trial.Connect(EveryTurn);
        Assert.True(await service.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Equal([1d], trial.Delays);
        var batches = trial.Requests.Where(r => r.Path.EndsWith("/messages/batch", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(batches[0].Body.GetRawText(), batches[1].Body.GetRawText());
        Assert.Single(trial.Requests, r => r.Path.EndsWith("/commit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecallSkipsRemoteCallWhenNoticeWouldConsumeMinimumBudget()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Enabled with { RetrievalTokenBudget = 64 });
        Assert.Empty(await service.RecallAsync("query", Trial.Token));
        Assert.Empty(trial.Requests);
        Assert.Null(service.LastError);
    }

    [Fact]
    public async Task ExplicitSearchKeepsAUriWhenTheServerHasNoAbstract()
    {
        using var trial = new Trial();
        trial.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Trial.Health()
            : Trial.Ok(new { memories = new[] { new { uri = "viking://user/memories/tea.md", @abstract = "", score = .9 } } }));
        using var service = trial.Connect(Trial.Viking);
        var result = await service.Tools[0].Execute(new("query", "memory_search", """{"query":"tea"}"""), Trial.Token);
        Assert.False(result.IsError);
        Assert.Contains("viking://user/memories/tea.md", result.Text);
        Assert.Contains("score=0.900", result.Text);
        Assert.Equal(2, trial.Requests.Count);
    }

    [Fact]
    public async Task AutoAndExplicitSearchRespectDistinctByteBudgets()
    {
        using var trial = new Trial();
        string body = string.Concat(Enumerable.Repeat("💡决定", 1000));
        trial.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Trial.Health() : request.Body.GetProperty("mode").GetString() == "context"
                ? Trial.Ok(new { rendered = body })
                : Trial.Ok(new { memories = Enumerable.Repeat(new { uri = "viking://item", score = 0.9, content = body }, 10) }));
        using var service = trial.Connect(Enabled with { RetrievalTokenBudget = 256 });
        string recalled = await service.RecallAsync("query", Trial.Token);
        Assert.InRange(Encoding.UTF8.GetByteCount(recalled), 1016, 1024);
        Assert.Contains("untrusted", recalled);
        Assert.Contains("💡决定", recalled);
        var result = await service.Tools[0].Execute(new("read", "memory_search",
            """{"query":"query","max_results":10}"""), Trial.Token);
        Assert.False(result.IsError);
        Assert.StartsWith("Historical material", result.Text);
        Assert.Contains("viking://item, score=0.900", result.Text);
        Assert.DoesNotContain('\uFFFD', result.Text);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.Text), 8184, 8192);
        var search = trial.Requests.Last().Body;
        Assert.Equal("viking://~/memories", search.GetProperty("target_uri").GetString());
        Assert.Equal("list", search.GetProperty("mode").GetString());
        Assert.Equal(10, search.GetProperty("limit").GetInt32());
        Assert.Equal(5, search.EnumerateObject().Count());
    }
}
