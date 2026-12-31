using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using QwenPaw.Core;
using QwenPaw.RemoteMemory;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private const string MemorySecret = "synthetic-remote-credential";
    private PawHost WithRemoteMemory() => new(_root.FullName, _loop)
    {
        MemoryKey = variable => variable == "TEST_PAW_KEY" ? MemorySecret : null
    };

    [Theory]
    [InlineData(RemoteMemoryBackend.Adbpg)]
    [InlineData(RemoteMemoryBackend.OpenViking)]
    public async Task RemoteMemoryTransfersOnlyTheOptedInLocalTurn(RemoteMemoryBackend backend)
    {
        bool viking = backend == RemoteMemoryBackend.OpenViking;
        var requests = new ConcurrentQueue<(string Path, JsonElement Body)>();
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapMethods("/{**path}", ["GET", "POST", "PATCH"], async (HttpContext http) =>
        {
            if (viking ? http.Request.Headers["X-API-Key"] != MemorySecret :
                http.Request.Headers.Authorization != "Token " + MemorySecret) return Results.Unauthorized();
            var path = http.Request.Path.Value!.TrimEnd('/');
            var json = http.Request.Method == "GET" ? default : await JsonSerializer.DeserializeAsync<JsonElement>(
                http.Request.Body, cancellationToken: http.RequestAborted);
            requests.Enqueue((path, json));
            if (path == "/health") return Results.Json(new { auth_mode = "api_key", account_id = "tenant", user_id = "user" });
            if (viking) return Results.Json(new { status = "ok", result = new { digest = "The key is cinnamon." } });
            return Results.Json(new { results = new[] { new { score = .9, content = "The key is cinnamon." } } });
        });
        await app.StartAsync(Token);
        var profile = new RemoteMemoryProfile(new(backend, app.Urls.Single(), CommitPolicy: viking
            ? OpenVikingCommitPolicy.EveryTurn : OpenVikingCommitPolicy.Auto), "TEST_PAW_KEY");
        await using var host = WithRemoteMemory();
        host.SaveRemoteMemory("default", profile);
        Assert.DoesNotContain(MemorySecret, host.Store.Setting("remote-memory:default"));
        var chat = host.CreateChat("default");
        await host.Runtime.Start(chat.Id, "Older conversation").Completion.WaitAsync(Token);
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && t.RequiresApproval);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "memory_remember");
        Assert.Empty(requests);
        Assert.NotEmpty(await host.ProbeRemoteMemoryAsync("default", Token));
        Assert.Single(requests);
        requests.Clear();
        host.SaveRemoteMemory("default", profile with { Options = profile.Options with { AutoRecall = true, AutoPersist = true } });
        foreach (var options in new RunOptions[] { new(Interactive: false), new(EnableTools: false), RunOptions.ScrollOnly(),
            new(IncludeWorkspaceContext: false), new(AllowedTools: ["memory_search"]) })
        {
            var restricted = host.Runtime.Start(chat.Id, "Private turn", options: options);
            Assert.Equal(RunState.Completed, (await restricted.Completion.WaitAsync(Token)).State);
            Assert.DoesNotContain(_loop.Tools, t => t.Description.Contains(profile.Label, StringComparison.Ordinal));
        }
        var remote = ChatSpec.Create("default", "Gateway", userId: "other", channel: "telegram", source: "channel");
        host.Store.SaveChat(remote);
        await host.Runtime.Start(remote.Id, "Other user").Completion.WaitAsync(Token);
        Assert.Empty(requests);

        var run = host.Runtime.Start(chat.Id, "Current turn");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Null(host.RemoteMemoryError("default"));
        Assert.Contains(_loop.Input, m => m.Text.Contains("cinnamon", StringComparison.Ordinal));
        var search = requests.Single(r => r.Path.EndsWith("/search", StringComparison.Ordinal));
        Assert.Equal("Current turn", search.Body.GetProperty("query").GetString());
        var write = requests.Single(r => r.Path.EndsWith(viking ? "/messages/batch" : "/add", StringComparison.Ordinal));
        var messages = write.Body.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(viking ? 2 : 1, messages.Length);
        Assert.Equal("Current turn", messages[0].GetProperty("content").GetString());
        if (viking)
        {
            Assert.Equal("answer", messages[1].GetProperty("content").GetString());
            Assert.Contains(requests, r => r.Path.EndsWith("/commit", StringComparison.Ordinal));
        }
        Assert.DoesNotContain("Older conversation", write.Body.ToString());
        Assert.DoesNotContain("Private turn", write.Body.ToString());
        Assert.DoesNotContain("headline", write.Body.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemoryReconnectedDuringApprovalRequiresAnotherReview(bool power)
    {
        await using var host = WithRemoteMemory();
        const string url = "http://127.0.0.1:1";
        void Connect()
        {
            if (power) host.SavePowerContext("default", new(new(url)));
            else host.SaveRemoteMemory("default", new(new(RemoteMemoryBackend.Adbpg, url), "TEST_PAW_KEY"));
        }
        Connect();
        var chat = host.CreateChat("default");
        _loop.Call = new("request", "memory_search", """{"query":"outdated"}""");
        var run = host.Runtime.Start(chat.Id, "Check the notes");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            if (power) host.SavePowerContext("default", null);
            else host.SaveRemoteMemory("default", null);
            Connect();
            decided = host.Tasks.Decide(approval, true);
        }
        Assert.True(decided);
        Assert.True(_loop.Result!.IsError);
        Assert.Contains("connection changed", _loop.Result.Text);
    }

    [Fact]
    public async Task RemoteMemorySwitchingIsAtomicAndMissingKeyKeepsLocalChatAvailable()
    {
        await using var host = WithRemoteMemory();
        host.SavePowerContext("default", new(new("https://example.org")));
        var profile = new RemoteMemoryProfile(new(RemoteMemoryBackend.Adbpg, "https://example.org"), "TEST_PAW_KEY");
        Assert.Throws<InvalidOperationException>(() => host.SaveRemoteMemory("default", profile with { KeyVariable = "UNSET" }));
        Assert.Throws<ArgumentException>(() => host.SaveRemoteMemory("default", profile with { KeyVariable = "QWENPAW_OAUTH_KEY" }));
        Assert.NotNull(host.PowerContext("default"));
        host.SaveRemoteMemory("default", profile);
        host.SavePowerContext("default", null);
        Assert.Null(host.PowerContext("default"));
        Assert.Equal(profile, host.RemoteMemory("default"));
        await using var offline = new PawHost(_root.FullName, _loop) { MemoryKey = _ => null };
        var chat = offline.CreateChat("default");
        var run = offline.Runtime.Start(chat.Id, "No credential");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains("unavailable", offline.RemoteMemoryError("default"));
        Assert.DoesNotContain(_loop.Tools, t => t.Description.Contains("ADBPG", StringComparison.Ordinal));
        host.SavePowerContext("default", new(new("https://example.net")));
        host.SaveRemoteMemory("default", null);
        Assert.Null(host.RemoteMemory("default"));
        Assert.Null(host.RemoteMemoryError("default"));
        Assert.NotNull(host.PowerContext("default"));
        host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        host.SaveRemoteMemory("editor", profile);
        await host.DeleteAgentAsync("editor");
        Assert.Null(host.Store.MemoryConnection("editor"));
    }
}
