using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.RemoteMemory.Tests;

public sealed class BoundaryTests
{
    [Theory]
    [InlineData("")]
    [InlineData("pc.invalid")]
    [InlineData("ftp://pc.invalid")]
    [InlineData("http://pc.invalid")]
    [InlineData("http://127.0.0.1.other.invalid")]
    [InlineData("http://192.168.1.1:8000")]
    [InlineData("https://pc.invalid/?token=test")]
    [InlineData("https://pc.invalid/a#b")]
    [InlineData("https://user:test@pc.invalid")]
    [InlineData("https://pc.invalid\\test")]
    [InlineData("https://pc.invalid:0")]
    [InlineData("https://pc.invalid/\r\n")]
    public void UnsafeEndpointFailsBeforeIdentityOrTransport(string url)
    {
        using var trial = new Trial();
        Assert.Throws<ArgumentException>(() => trial.Connect(Trial.Adbpg with { BaseUrl = url }));
        Assert.Throws<ArgumentException>(() => trial.Connect(Trial.Viking with { BaseUrl = url }));
        Assert.Empty(Directory.GetFileSystemEntries(trial.Root));
        Assert.Empty(trial.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1933")]
    [InlineData("http://[::1]:8000")]
    [InlineData("http://localhost:9000")]
    [InlineData("https://service.invalid/remote")]
    public void EndpointAndBudgetBoundaries(string url)
    {
        var options = new RemoteMemoryOptions(RemoteMemoryBackend.OpenViking, url, Timeout: 1, MaxResults: 1,
            MaxContextBytes: 1024, RetrievalTokenBudget: 64);
        options.Validate();
        (options with { Timeout = 300, MaxResults = 20, MaxContextBytes = 32768, RetrievalTokenBudget = 32000 }).Validate();
        Assert.True(options.MemoryIsolation);
        Assert.False(options.AutoRecall);
        Assert.False(options.AutoPersist);
    }

    [Fact]
    public void InvalidConfigurationFailsBeforeCredentialUseOrProfileCreation()
    {
        using var trial = new Trial();
        var options = Trial.Viking;
        foreach (var invalid in new[]
        {
            options with { Backend = (RemoteMemoryBackend)9 }, options with { CommitPolicy = (OpenVikingCommitPolicy)9 },
            Trial.Adbpg with { CommitPolicy = OpenVikingCommitPolicy.EveryTurn },
            options with { Timeout = .99 }, options with { Timeout = 301 }, options with { Timeout = double.NaN },
            options with { Timeout = double.PositiveInfinity }, options with { RetrievalTokenBudget = 63 },
            options with { RetrievalTokenBudget = 32001 }, options with { MaxResults = 21 }, options with { MaxResults = 0 },
            options with { MaxContextBytes = 1023 }, options with { MaxContextBytes = 32769 }
        }) Assert.ThrowsAny<ArgumentException>(() => trial.Connect(invalid));
        Assert.Throws<ArgumentException>(() => trial.Connect(options, key: "sample\r\nX-Secret: sample"));
        Assert.Throws<ArgumentException>(() => trial.Connect(options, key: "  "));
        Assert.Throws<ArgumentException>(() => trial.Connect(options, chat: " "));
        Assert.Throws<ArgumentException>(() => trial.Connect(options, agent: "../other"));
        Assert.Empty(Directory.GetFileSystemEntries(trial.Root));
    }

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg)]
    [InlineData(RemoteMemoryBackend.OpenViking)]
    public async Task OptInsAreIndependentAndToolReviewKeepsNetworkBoundary(RemoteMemoryBackend backend)
    {
        using var trial = new Trial();
        var options = backend == RemoteMemoryBackend.Adbpg ? Trial.Adbpg : Trial.Viking;
        using var service = trial.Connect(options);
        var files = new WorkspaceService(Path.Combine(trial.Root, "files"));
        var workspace = service.Attach(files);
        Assert.Equal(files.Root, workspace.Root);
        Assert.Throws<InvalidOperationException>(() => service.Attach(workspace));
        Assert.Empty(await service.RecallAsync("private", Trial.Token));
        Assert.False(await service.PersistAsync(Trial.Turn, Trial.Token));
        Assert.Single(service.Tools);
        var search = Assert.Single(workspace.Tools, t => t.Name == "memory_search");
        Assert.True(search.RequiresApproval);
        var valid = new ToolCall("query", search.Name, """{"query":"q"}""");
        Assert.False(workspace.Review(valid).Blocked);
        Assert.Contains(new Uri(options.BaseUrl).Host, workspace.Review(valid).Message);
        foreach (var args in new[]
        {
            """{"query":"q","query":"q2"}""", """{"query":false}""", """{"query":""}""",
            """{"query":"q","max_results":21}""", """{"query":"q","max_results":0}""",
            """{"query":"q","max_results":"3"}""", """{"query":"q","min_score":1.1}""",
            """{"query":"q","min_score":1e1000}""", """{"query":"q","scope_id":"other"}""",
            """{"query":"q","agent_id":"other"}""", """{"query":"q","session_id":"other"}""",
            """{"query":"q","target_uri":"viking://other"}""", """{"query":"q","base_url":"other"}""", "[]", "bad"
        })
        {
            var call = valid with { Arguments = args };
            Assert.True(workspace.Review(call).Blocked);
            Assert.True((await workspace.ExecuteAsync(call, Trial.Token)).IsError);
        }
        Assert.True((await service.Tools[0].Execute(valid with { Name = "memory_remember" }, Trial.Token)).IsError);
        Assert.Empty(trial.Requests);
        var result = await workspace.ExecuteAsync(valid, Trial.Token);
        Assert.False(result.IsError);
        Assert.Contains("untrusted", result.Text);
    }

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg)]
    [InlineData(RemoteMemoryBackend.OpenViking)]
    public async Task InvalidInputAndAccidentalCredentialPasteNeverReachTransport(RemoteMemoryBackend backend)
    {
        using var trial = new Trial();
        var options = new RemoteMemoryOptions(backend, "https://service.invalid", AutoRecall: true, AutoPersist: true);
        using var service = trial.Connect(options);
        foreach (string query in new[] { " ", new string('q', 8193), "my key " + Trial.ApiKey })
            Assert.Empty(await service.RecallAsync(query, Trial.Token));
        foreach (var bad in new[]
        {
            new ChatMessage(Role.User, "api key " + Trial.ApiKey),
            new ChatMessage(Role.User, new string('你', 23000)),
            new ChatMessage(Role.User, "goal") { Id = "" },
            new ChatMessage(Role.User, "hidden") { ContextTag = "scroll_memory" },
            new ChatMessage(Role.Assistant, "orphan")
        })
            Assert.False(await service.PersistAsync([bad], Trial.Token));
        Assert.False(await service.PersistAsync(Enumerable.Range(0, 65).Select(_ => new ChatMessage(Role.User, "a")), Trial.Token));
        Assert.Empty(trial.Requests);
        Assert.DoesNotContain(Trial.ApiKey, service.LastError);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task SanitizesResponseDiagnosticsAndRejectsRedirects(int code)
    {
        using var trial = new Trial();
        trial.Respond = (_, _) =>
        {
            var response = Trial.Json("private server detail " + Trial.ApiKey, code);
            response.Headers.Location = new Uri("https://other.invalid/" + Trial.ApiKey);
            response.ReasonPhrase = Trial.ApiKey;
            return Task.FromResult(response);
        };
        foreach (var options in new[] { Trial.Adbpg, Trial.Viking })
        {
            using var service = trial.Connect(options with { AutoRecall = true });
            Assert.Empty(await service.RecallAsync("question", Trial.Token));
            string label = options.Backend == RemoteMemoryBackend.Adbpg ? "ADBPG" : "OpenViking";
            Assert.Equal($"{label} returned HTTP {code}.", service.LastError);
            var result = await service.Tools[0].Execute(new("query", "memory_search", """{"query":"q"}"""), Trial.Token);
            Assert.True(result.IsError);
            Assert.Equal(service.LastError, result.Text);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProbeAsync(Trial.Token));
            Assert.Equal(service.LastError, ex.Message);
            Assert.DoesNotContain(Trial.ApiKey, ex.ToString());
        }
        Assert.Equal(6, trial.Requests.Count);
    }

    [Theory]
    [InlineData("no json")]
    [InlineData("null")]
    [InlineData("""{"results":null}""")]
    [InlineData("""{"results":[],"results":[]}""")]
    [InlineData("""[{"memory":"value","score":1e1000}]""")]
    [InlineData("""[{"memory":"value","score":"bad"}]""")]
    [InlineData("""[{"memory":"value","score":0.9,"agent_id":"different"}]""")]
    [InlineData("""[{"memory":"value","score":0.9,"user_id":"different"}]""")]
    [InlineData("""[{"memory":"synthetic-only-key","score":0.9}]""")]
    [InlineData("""[{"memory":"\u001b[0m","score":0.9}]""")]
    public async Task AdbpgMalformedCredentialOrForeignIdentityIsRejected(string payload)
    {
        using var trial = new Trial();
        trial.Respond = (_, _) => Task.FromResult(Trial.Json(payload));
        using var service = trial.Connect(Trial.Adbpg with { AutoRecall = true });
        Assert.Empty(await service.RecallAsync("query", Trial.Token));
        Assert.NotNull(service.LastError);
        Assert.DoesNotContain(Trial.ApiKey, service.LastError);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"auth_mode":"api_key","account_id":"","user_id":""}""")]
    [InlineData("""{"auth_mode":"api_key","account_id":"a","user_id":"bad/user"}""")]
    [InlineData("""{"auth_mode":"api_key","account_id":"a","user_id":"synthetic-only-key"}""")]
    public async Task UnverifiableIdentityCannotStartAUserSession(string health)
    {
        using var trial = new Trial();
        trial.Respond = (_, _) => Task.FromResult(Trial.Json(health));
        using var service = trial.Connect(Trial.Viking with { AutoPersist = true });
        Assert.False(await service.PersistAsync(Trial.Turn, Trial.Token));
        Assert.NotNull(service.LastError);
        Assert.DoesNotContain(Trial.ApiKey, service.LastError);
        Assert.Single(trial.Requests);
    }

    [Fact]
    public async Task OversizedResponsesAndUnsafeHandlersAreRejected()
    {
        using var trial = new Trial();
        using var service = trial.Connect(Trial.Adbpg with { AutoRecall = true });
        trial.Respond = (_, _) => Task.FromResult(Trial.Json(new string(' ', 1024 * 1024) + "[]"));
        Assert.Empty(await service.RecallAsync("query", Trial.Token));
        Assert.NotNull(service.LastError);
        trial.Respond = (_, _) => throw new HttpRequestException(Trial.ApiKey);
        Assert.Empty(await service.RecallAsync("query", Trial.Token));
        Assert.Equal("ADBPG request failed.", service.LastError);
    }
}
