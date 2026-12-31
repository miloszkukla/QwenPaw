using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed class PowerContextHostTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-remote-memory-");
    private readonly TestLoop _loop = new();
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PowerContextHostTests() => _host = new(_root.FullName, _loop);

    [Fact]
    public async Task CurrentTurnOnlyCanBeSavedAndRevocationDuringGenerationTakesEffect()
    {
        var requests = new ConcurrentQueue<(string Path, JsonElement Body)>();
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/v1/memory/{method}", async (HttpContext http, string method) =>
        {
            var json = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body,
                cancellationToken: http.RequestAborted);
            requests.Enqueue((method, json));
            return method == "search" ? Results.Json(new
            {
                hits = new[] { new { score = .9, text = "Workspace otter", matched_by = new[] { "fts" },
                    citation = new { entry_id = "one", entry_version_id = "v1",
                        memory_ref = new { family = "memory", artifact_id = "note", revision = 2 } } } }
            }) : Results.Json(new { ok = true });
        });
        await app.StartAsync(Token);
        var profile = new PowerContextProfile(new(app.Urls.Single(), AutoRecall: true, AutoPersist: true));
        _host.SavePowerContext("default", profile);
        Assert.Empty(requests);
        var chat = _host.CreateChat("default");
        _host.Store.Append(chat.Id, new(Role.User, "An older conversation"));
        _host.Store.Append(chat.Id, new(Role.Assistant, "Kept on disk"));
        var run = _host.Runtime.Start(chat.Id, "One current request");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Input, m => m.Text.Contains("Workspace otter", StringComparison.Ordinal));
        var operations = requests.ToArray();
        Assert.Equal(["search", "remember"], operations.Select(x => x.Path));
        Assert.Equal("One current request", operations[0].Body.GetProperty("query").GetString());
        string? scope = operations[0].Body.GetProperty("scope_id").GetString();
        Assert.EndsWith(":agent:default", scope);
        Assert.Equal(scope, operations[1].Body.GetProperty("scope_id").GetString());
        var saved = operations[1].Body.GetProperty("text").GetString()!;
        Assert.Contains("One current request", saved);
        Assert.Contains("Ready to proceed", saved);
        Assert.DoesNotContain("older conversation", saved);
        Assert.DoesNotContain("Kept on disk", saved);
        Assert.DoesNotContain("private reasoning", saved);
        Assert.DoesNotContain("hidden headline", saved);

        _loop.BeforeReply = () => _host.SavePowerContext("default", null);
        var changed = _host.Runtime.Start(chat.Id, "Do not retain this answer");
        Assert.Equal(RunState.Completed, (await changed.Completion.WaitAsync(Token)).State);
        Assert.Equal(["search", "remember", "search"], requests.Select(x => x.Path));
        Assert.Null(_host.PowerContext("default"));
    }

    [Fact]
    public async Task OnlyFullLocalToolsOfferTheRemoteBackend()
    {
        _host.SavePowerContext("default", new(new("http://127.0.0.1:8000")));
        var chat = _host.CreateChat("default");
        Assert.Equal(RunState.Completed, (await _host.Runtime.Start(chat.Id, "with tools").Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && t.RequiresApproval);
        Assert.Contains(_loop.Tools, t => t.Name == "memory_remember" && t.RequiresApproval);

        foreach (var options in new RunOptions[] { new(Interactive: false), new(EnableTools: false), RunOptions.ScrollOnly(),
            new(IncludeWorkspaceContext: false), new(AllowedTools: ["memory_remember"]) })
        {
            var run = _host.Runtime.Start(chat.Id, "Restricted", options: options);
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            Assert.DoesNotContain(_loop.Tools, t => t.Name == "memory_remember");
        }
        var remote = ChatSpec.Create("default", "Gateway", userId: "another-user", channel: "telegram", source: "channel");
        _host.Store.SaveChat(remote);
        await _host.Runtime.Start(remote.Id, "Remote").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "memory_remember");
    }

    [Fact]
    public async Task ConfigurationValidatesBeforeSaveAndIsNotReusedByAReplacementAgent()
    {
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        _host.SavePowerContext("editor", new(new("https://example.org")));
        var variable = "UNSET_POWER_CONTEXT_" + Guid.NewGuid().ToString("N");
        Assert.Throws<InvalidOperationException>(() => _host.SavePowerContext("editor", new(new("https://example.net"), variable)));
        Assert.Throws<ArgumentException>(() => _host.SavePowerContext("editor", new(new("http://example.org"))));
        Assert.Throws<ArgumentException>(() => _host.SavePowerContext("editor", new(new("https://example.org"), "raw token")));
        Assert.Equal("https://example.org", _host.PowerContext("editor")!.Options.BaseUrl);
        Assert.Null(_host.PowerContext("default"));
        await _host.DeleteAgentAsync("editor");
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        Assert.Null(_host.PowerContext("editor"));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class TestLoop : IAgentLoop
    {
        public IReadOnlyList<ChatMessage> Input = [];
        public IReadOnlyList<ToolDefinition> Tools = [];
        public Action? BeforeReply;

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Input = request.History;
            Tools = request.Tools;
            await Task.Yield();
            BeforeReply?.Invoke();
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant,
                "Ready to proceed\n⟦ hidden headline ⟧", Reasoning: "private reasoning"));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);
    }
}
