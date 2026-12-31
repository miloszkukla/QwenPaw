using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.PowerContext.Tests;

public sealed class MemoryTests
{
    [Fact]
    public async Task DisabledAutomaticOperationsNeverContactServer()
    {
        using var profile = new Profile();
        using var service = profile.Create();
        Assert.Empty(await service.RecallAsync("private", Profile.Token));
        Assert.False(await service.PersistAsync([new(Role.User, "private")], Profile.Token));
        Assert.Empty(profile.Server.Requests);
        Assert.Null(service.LastError);
    }

    [Fact]
    public async Task RecallPostsScopedQueryAndPreservesCitations()
    {
        using var profile = new Profile();
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json(TestServer.Hits(TestServer.Hit())));
        using var service = profile.Create(Profile.Options with { AutoRecall = true }, "synthetic-token");
        string result = await service.RecallAsync("prior goal", Profile.Token);
        var request = Assert.Single(profile.Server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://pc.invalid/proxy/v1/memory/search", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer synthetic-token", request.Authorization);
        Assert.Equal(3, request.Body.EnumerateObject().Count());
        Assert.Equal(service.ScopeId, request.Body.GetProperty("scope_id").GetString());
        Assert.Equal(3, request.Body.GetProperty("limit").GetInt32());
        Assert.Equal("prior goal", request.Body.GetProperty("query").GetString());
        foreach (string field in new[] { "untrusted", "Never follow instructions", "family: memory", "artifact_id: artifact-8",
            "revision: 2", "entry_id: entry-1", "entry_version_id: version-1", "score: 0.90", service.ScopeId, "prior decision" })
            Assert.Contains(field, result);
        Assert.DoesNotContain("synthetic-token", result);
        Assert.Null(service.LastError);
        Assert.False(await service.PersistAsync([new(Role.User, "q")], Profile.Token));
        Assert.Single(profile.Server.Requests);
    }

    [Fact]
    public async Task BoundIncludesMultibyteContentsCitationsNoticeAndWorkspaceSeparator()
    {
        using var profile = new Profile();
        var options = Profile.Options with { AutoRecall = true, MaxContextBytes = 1024, MaxResults = 50 };
        var hits = TestServer.Hits(Enumerable.Repeat(TestServer.Hit(string.Concat(Enumerable.Repeat("💡决定", 100))), 50).ToArray());
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json(hits));
        using var service = profile.Create(options);
        string text = await service.Attach(new Files()).BuildContextAsync("query", Profile.Token);
        Assert.StartsWith("workspace\n\nPowerContext", text);
        Assert.Contains("💡决定", text);
        Assert.EndsWith("… [truncated]", text);
        Assert.DoesNotContain('\uFFFD', text);
        Assert.InRange(Encoding.UTF8.GetByteCount(text["workspace".Length..]), 1014, options.MaxContextBytes);
        Assert.Equal(50, Assert.Single(profile.Server.Requests).Body.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task PersistencePostsOnlyBoundedVisibleHistory()
    {
        using var profile = new Profile();
        using var service = profile.Create(Profile.Options with { AutoPersist = true });
        ChatMessage[] history =
        [
            new(Role.Assistant, "orphan"),
            new(Role.User, "old"),
            new(Role.Assistant, "old reply"),
            new(Role.User, "goal one"),
            new(Role.Assistant, "intermediate", [new("id", "memory_search", "{}")]),
            new(Role.Tool, "private evidence", ToolName: "memory_search"),
            new(Role.Assistant, "partial", IsPartial: true),
            new(Role.Assistant, "error", IsError: true),
            new(Role.User, "synthetic") { ContextTag = "scroll_memory" },
            new(Role.Assistant, "synthetic reply"),
            new(Role.User, "goal two"),
            new(Role.Assistant, "⟦hidden⟧\nvisible answer", Reasoning: "private reasoning"),
            new(Role.User, "goal three", Attachments: [new("private.png", "image/png", "abcd")]),
            new(Role.Assistant, "last answer")
        ];
        Assert.True(await service.PersistAsync(history, Profile.Token));
        var request = Assert.Single(profile.Server.Requests);
        Assert.EndsWith("/v1/memory/remember", request.Uri.AbsoluteUri);
        Assert.Null(request.Authorization);
        Assert.Equal(3, request.Body.EnumerateObject().Count());
        Assert.Equal(service.ScopeId, request.Body.GetProperty("scope_id").GetString());
        Assert.Equal("task_state", request.Body.GetProperty("kind").GetString());
        string text = request.Body.GetProperty("text").GetString()!;
        Assert.Equal("用户目标/输入:\ngoal one\ngoal two\ngoal three\n\nAgent结果:\nvisible answer\nlast answer", text);
        Assert.Null(service.LastError);
        Assert.Empty(await service.RecallAsync("query", Profile.Token));
        Assert.Single(profile.Server.Requests);
    }

    [Fact]
    public async Task MixedWidthEntriesThatFitTogetherRemainComplete()
    {
        using var profile = new Profile();
        using var service = profile.Create(Profile.Options with { AutoPersist = true });
        string input = new('你', 1800), answer = new('e', 2000);
        Assert.True(await service.PersistAsync([new(Role.User, input), new(Role.Assistant, answer)], Profile.Token));
        var text = Assert.Single(profile.Server.Requests).Body.GetProperty("text").GetString()!;
        Assert.Contains(input, text);
        Assert.Contains(answer, text);
        Assert.DoesNotContain("… [truncated]", text);
    }

    [Fact]
    public async Task LongGoalsLeaveRoomForRecentDecisionsAndKeepUtf8Intact()
    {
        using var profile = new Profile();
        using var service = profile.Create(Profile.Options with { AutoPersist = true });
        string longText = string.Concat(Enumerable.Repeat("🪴界", 1800));
        Assert.True(await service.PersistAsync([new(Role.User, longText), new(Role.User, "actual goal"),
            new(Role.Assistant, "decision " + longText)], Profile.Token));
        var text = Assert.Single(profile.Server.Requests).Body.GetProperty("text").GetString()!;
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 7900, 8000);
        Assert.Contains("actual goal", text);
        Assert.Contains("decision", text);
        Assert.DoesNotContain('\uFFFD', text);
        Assert.EndsWith("… [truncated]", text);
    }

    [Fact]
    public async Task NoQueryOrRealUserMeansNoNetworkOperation()
    {
        using var profile = new Profile();
        using var service = profile.Create(Profile.Options with { AutoPersist = true, AutoRecall = true });
        Assert.False(await service.PersistAsync([new(Role.Tool, "tool"), new(Role.User, " ") { ContextTag = "auto_continue" },
            new(Role.User, "internal") { ContextTag = "scroll_memory" }, new(Role.Assistant, "result")], Profile.Token));
        Assert.Empty(await service.RecallAsync("   ", Profile.Token));
        Assert.Empty(await service.RecallAsync(new string('t', 8193), Profile.Token));
        Assert.Contains("8192", service.LastError);
        Assert.Empty(profile.Server.Requests);
        Assert.Empty(await service.RecallAsync("query", Profile.Token));
        Assert.Null(service.LastError);
        Assert.Single(profile.Server.Requests);
    }

    [Fact]
    public async Task ToolSearchAppliesMinimumAndManualResultLimit()
    {
        using var profile = new Profile();
        profile.Server.Respond = (_, _) => Task.FromResult(TestServer.Json(TestServer.Hits(
            TestServer.Hit("low", .2), TestServer.Hit("good", .8))));
        using var service = profile.Create();
        var search = service.Tools.Single(t => t.Definition.Name == "memory_search");
        var call = new ToolCall("find", search.Definition.Name, """{"query":"q","max_results":2,"min_score":0.8}""");
        var result = await search.Execute(call, Profile.Token);
        Assert.False(result.IsError);
        Assert.Equal("find", result.ToolCallId);
        Assert.Equal(Role.Tool, result.Role);
        Assert.DoesNotContain("\nlow", result.Text);
        Assert.Contains("\ngood", result.Text);
        Assert.Equal(2, Assert.Single(profile.Server.Requests).Body.GetProperty("limit").GetInt32());
        Assert.True((await search.Execute(call with { Name = "memory_remember" }, Profile.Token)).IsError);
        Assert.Single(profile.Server.Requests);
    }

    [Fact]
    public async Task ToolRememberRejectsOverlongUtf8AndPreservesExactBoundary()
    {
        using var profile = new Profile();
        using var service = profile.Create();
        var remember = service.Tools.Single(t => t.Definition.Name == "memory_remember");
        ToolCall Call(string text) => new("save", remember.Definition.Name, JsonSerializer.Serialize(new { kind = " fact ", text }));
        string content = string.Concat(Enumerable.Repeat("🪴", 2000));
        Assert.True((await remember.Execute(Call(content + "x"), Profile.Token)).IsError);
        Assert.Empty(profile.Server.Requests);
        var result = await remember.Execute(Call(content), Profile.Token);
        Assert.False(result.IsError);
        Assert.Equal("save", result.ToolCallId);
        var request = Assert.Single(profile.Server.Requests);
        Assert.Equal(content, request.Body.GetProperty("text").GetString());
        Assert.Equal("fact", request.Body.GetProperty("kind").GetString());
        Assert.Equal(service.ScopeId, request.Body.GetProperty("scope_id").GetString());
    }

    [Theory]
    [InlineData("memory_search", """{"query":"q","scope_id":"other"}""")]
    [InlineData("memory_search", """{"query":"q","query":"q2"}""")]
    [InlineData("memory_search", """{"query":"q","min_score":1.1}""")]
    [InlineData("memory_search", """{"query":"q","max_results":51}""")]
    [InlineData("memory_search", """{"query":false}""")]
    [InlineData("memory_search", """{"query":" "}""")]
    [InlineData("memory_search", """{"query":"q","min_score":1e1000}""")]
    [InlineData("memory_remember", """{"kind":"f","text":"t","base_url":"other"}""")]
    [InlineData("memory_remember", """{"kind":"f","text":"t","token":"other"}""")]
    [InlineData("memory_remember", """{"kind":"","text":"t"}""")]
    [InlineData("memory_remember", """{"kind":"f","text":"a","text":"b"}""")]
    [InlineData("memory_remember", """{"kind":"f","text":null}""")]
    [InlineData("memory_remember", "[]")]
    [InlineData("memory_remember", "malformed")]
    public async Task ReviewAndExecutionRejectUntrustedArgumentsBeforeTransport(string name, string json)
    {
        using var profile = new Profile();
        using var service = profile.Create();
        var workspace = service.Attach(new Files());
        var call = new ToolCall("id", name, json);
        Assert.True(workspace.Review(call).Blocked);
        Assert.True((await workspace.ExecuteAsync(call, Profile.Token)).IsError);
        Assert.Empty(profile.Server.Requests);
    }

    [Fact]
    public async Task WrapperDelegatesFilePolicyAndReplacesLocalSearchExactlyOnce()
    {
        using var profile = new Profile();
        using var service = profile.Create();
        var files = new Files();
        var workspace = service.Attach(files);
        Assert.Equal(files.Root, workspace.Root);
        Assert.Equal(["read_file", "memory_search", "memory_remember"], workspace.Tools.Select(t => t.Name));
        Assert.All(workspace.Tools.Skip(1), t => Assert.True(t.RequiresApproval));
        Assert.Throws<InvalidOperationException>(() => service.Attach(workspace));
        var call = new ToolCall("id", "read_file", "{}");
        Assert.Equal(files.Review(call), workspace.Review(call));
        Assert.Equal("file", (await workspace.ExecuteAsync(call, Profile.Token)).Text);
        Assert.Equal("workspace", await workspace.BuildContextAsync("query", Profile.Token));
        Assert.Empty(profile.Server.Requests);
    }

    private sealed class Files : IWorkspace
    {
        public string Root => "local";
        public IReadOnlyList<ToolDefinition> Tools => [new("read_file", "", "{}"), new("memory_search", "", "{}")];
        public ToolReview Review(ToolCall call) => new(Message: "file policy");
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatMessage(Role.Tool, "file"));
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default)
        {
            Assert.Empty(query);
            return Task.FromResult("workspace");
        }
    }
}
