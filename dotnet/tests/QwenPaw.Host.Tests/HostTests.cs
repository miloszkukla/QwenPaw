using System.Runtime.CompilerServices;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed class HostTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-host-");
    private readonly ReplyLoop _loop = new();
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public HostTests() => _host = new(_root.FullName, _loop);

    [Fact]
    public async Task DefaultProfileIsLocalAndNeverDownloadsOrStartsAModelImplicitly()
    {
        Assert.Equal("default", _host.CurrentAgent.Id);
        Assert.Equal(ModelRouter.Local.Id, _host.CurrentAgent.ProviderId);
        Assert.False(_host.Models.IsRunning);
        Assert.Equal("max", _host.Provider("codex").ReasoningEffort);
        Assert.Equal("fast", _host.Provider("codex").ServiceTier);
        Assert.Contains(_host.Store.Providers(), p => p.Id == "dashscope");
        Assert.Contains(_host.Store.Providers(), p => p.Kind == ProviderKind.Ollama);
        var chat = _host.CreateChat("default");
        var run = _host.Runtime.Start(chat.Id, "One question");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Tools, t => t.Name == "recall_history");
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search");
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "execute_shell_command");
        Assert.Contains(_loop.Input, m => m.Role == Role.System);
        Assert.True(new ScrollContextManager(_host.Store, chat).State.InputTokens < 6000);
        Assert.False(_host.Models.IsRunning);
        Assert.Equal("One question", _host.Chat(chat.Id).Name);
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal("answer", EvictionIndex.VisibleText(reopened.Store.History(chat.Id).Last()));
        Assert.Equal(2, reopened.Store.History(chat.Id).Count);
        Assert.Single(reopened.Store.Agents());
    }

    [Fact]
    public async Task BrowserToolsAndSemanticMemoryAreOptInAndRemainApprovalGated()
    {
        var chat = _host.CreateChat("default");
        var plain = _host.Memory("default");
        Assert.False(plain.EmbeddingsEnabled);
        _host.SaveEmbeddings("default", new(Media.EmbeddingBackend.Ollama, "http://localhost:11434", "test", 768));
        Assert.True(_host.Memory("default").EmbeddingsEnabled);
        Assert.Same(_host.Memory("default"), _host.Memory("default"));
        Assert.Throws<ArgumentException>(() => _host.SaveEmbeddings("default",
            new(Media.EmbeddingBackend.Ollama, "http://localhost:11434", "test", 9000)));
        _host.Browser.Enable("default", new(AllowedOrigins: ["https://example.org"]));
        var run = _host.Runtime.Start(chat.Id, "first");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Tools, t => t.Name == "browser" && t.RequiresApproval);
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && t.RequiresApproval);
        await _host.Browser.DisableAsync("default");
        _host.SaveEmbeddings("default", null);
        await _host.Runtime.Start(chat.Id, "second").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "browser");
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && !t.RequiresApproval);
    }

    [Fact]
    public async Task PerRunAllowlistCanOnlyReduceWorkspaceAndExtensionAccess()
    {
        var chat = _host.CreateChat("default");
        _host.Browser.Enable("default", new(AllowedOrigins: ["https://example.org"]));
        string[] allowed = ["memory_search", "execute_shell_command"];
        var run = _host.Runtime.Start(chat.Id, "limited", options: new(AllowedTools: allowed));
        allowed[0] = "browser";
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal("memory_search", Assert.Single(_loop.Tools).Name);
        await _host.Runtime.Start(chat.Id, "none", options: new(AllowedTools: [])).Completion.WaitAsync(Token);
        Assert.Empty(_loop.Tools);
        await _host.Runtime.Start(chat.Id, "only recall", options: new(AllowedTools: ["recall_history"])).Completion.WaitAsync(Token);
        Assert.Equal("recall_history", Assert.Single(_loop.Tools).Name);
    }

    [Fact]
    public void VoiceRequiresAnExplicitSingleBackendAndNeverStoresAnApiKey()
    {
        Assert.Null(_host.Voice("default"));
        Assert.Throws<ArgumentException>(() => _host.SaveVoice("default", new()));
        VoiceProfile profile = new(Remote: new("https://example.org/v1", "whisper", "SPEECH_KEY", "pl"));
        _host.SaveVoice("default", profile);
        Assert.Equal(profile, _host.Voice("default"));
        _host.SaveVoice("default", null);
        Assert.Null(_host.Voice("default"));
    }

    [Fact]
    public async Task SelectDifferentAgentsAndProtectTheirWorkspaces()
    {
        _host.SaveAgent(new("research", "Research", "Be brief", "codex"), true);
        _host.SelectAgent("research");
        Assert.Equal("research", _host.CurrentAgent.Id);
        Assert.Throws<ArgumentException>(() => _host.SaveAgent(new("../private", "Bad", "", "codex"), true));
        Assert.Throws<InvalidOperationException>(() => _host.SaveAgent(new("Research", "Duplicate", "", "codex"), true));
        var one = _host.Workspace("default");
        var two = _host.Workspace("research");
        Assert.NotEqual(one.Root, two.Root);
        await one.WriteTextAsync("private.md", "one", Token);
        Assert.DoesNotContain(two.ListFiles(), f => f.Name == "private.md");
        Assert.Contains(two.ListFiles(), f => f.Name == "AGENTS.md");
        Assert.NotEmpty(two.ListSkills());
    }

    [Fact]
    public async Task HeartbeatReadsTheEditedFileAtRunTimeAndItsOwnHistoryAfterRestart()
    {
        var files = _host.Workspace("default");
        var job = _host.SaveHeartbeat("default", new("90s", HeartbeatTarget.Inbox), true);
        Assert.Empty(_host.Jobs("default"));
        Assert.Equal(90, job.Schedule.RepeatEverySeconds);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Skipped, Assert.Single(_host.Scheduler.GetHistory(job.Id)).Status);
        Assert.False(_loop.Started.Task.IsCompleted);
        await files.WriteTextAsync("HEARTBEAT.md", "Report on my pending checklist", Token);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Success, _host.Scheduler.GetHistory(job.Id)[0].Status);
        var item = Assert.Single(_host.Inbox.Query("default").Events);
        Assert.Equal(("heartbeat", "heartbeat_result", "answer"), (item.SourceType, item.EventType, item.Body));
        Assert.NotNull(_host.Inbox.GetTrace("default", item.RunId!));
        Assert.Equal("Report on my pending checklist", _loop.Input[^1].Text);
        var next = _host.Heartbeat("default")!.NextRunAt;
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal(next, reopened.Heartbeat("default")!.NextRunAt);
        var update = reopened.SaveHeartbeat("default", new("90s"), true);
        Assert.Equal(next, reopened.Heartbeat("default")!.NextRunAt);
        await reopened.Workspace("default").WriteTextAsync("HEARTBEAT.md", "Run the second check", Token);
        await reopened.Scheduler.RunNowAsync(update.Id, Token);
        Assert.Equal("Run the second check", _loop.Input[^1].Text);
        Assert.Single(reopened.Inbox.Query("default").Events);
        Assert.Equal("heartbeat", Assert.Single(reopened.Store.Chats("default")).Source);
    }

    [Fact]
    public async Task LastHeartbeatUsesASuccessfulChannelAndWithholdsTheLocalChecklistHistory()
    {
        var files = _host.Workspace("default");
        await files.WriteTextAsync("HEARTBEAT.md", "private local reminder", Token);
        var job = _host.SaveHeartbeat("default", new(), false);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        using var channel = new FakeChannel();
        var bridge = new ChannelBridge(_host, "default", channel);
        await bridge.HandleAsync(new("telegram", "evt1", "sender", "session", new("room", "thread"), "hello", true), Token);
        Assert.Single(channel.Sent);
        await files.WriteTextAsync("HEARTBEAT.md", "Check public status", Token);
        _host.SaveHeartbeat("default", new(Target: HeartbeatTarget.Last), true);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal(channel.Sent[0], channel.Sent[1]);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("private local reminder", StringComparison.Ordinal));
        Assert.Empty(_loop.Tools);
        Assert.Equal("Check public status", Assert.Single(_loop.Input, m => m.IsRequest).Text);
    }

    [Fact]
    public async Task ScheduledJobsAreDurableIsolatedAndRunWithoutInteractiveExtensions()
    {
        var job = _host.SaveJob(new("default", "Briefing", "Write the briefing"),
            JobSchedule.Once(DateTimeOffset.UtcNow.AddDays(1)));
        _host.Store.SetSetting("scheduling-tools:default", "1");
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Success, Assert.Single(_host.Scheduler.GetHistory(job.Id)).Status);
        var chat = Assert.Single(_host.Store.Chats("default"));
        Assert.Equal("cron", chat.Source);
        var item = Assert.Single(_host.Inbox.Query("default").Events);
        Assert.Equal("answer", item.Body);
        Assert.NotNull(_host.Inbox.GetTrace("default", item.RunId!));
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "schedule_task");
        _host.Scheduler.Pause(job.Id);
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.False(Assert.Single(reopened.Jobs("default")).Job.Enabled);
        await reopened.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(2, reopened.Store.UserMessageCount(chat.Id));
        Assert.Single(reopened.Store.Chats("default"));
    }

    [Fact]
    public async Task ReusedIdsFromDifferentChannelServersDoNotMixHistoryOrDeliveries()
    {
        using var channel = new FakeChannel();
        var incoming = new IncomingMessage("telegram", "event", "user", "room", new("room"), "question", false);
        foreach (var scope in new[] { "account-a", "account-b" })
        {
            var bridge = new ChannelBridge(_host, "default", channel, scope);
            await bridge.HandleAsync(incoming, Token);
            await bridge.HandleAsync(incoming, Token);
        }
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal(2, _host.Store.Chats("default").Count);
        Assert.Single(_loop.Input, m => m.IsRequest);
    }

    [Theory]
    [InlineData("matrix", "https://matrix.example.org", "@bot:example.org")]
    [InlineData("mattermost", "https://example.org/chat/", null)]
    [InlineData("discord", null, null)]
    [InlineData("onebot", null, "98765")]
    public void CanSaveChannelConfigurationWithoutStartingAListener(string name, string? server, string? bot)
    {
        ChannelConfig config = new(name, ["sender"], ["room"], Server: server, BotId: bot);
        _host.SaveChannel("default", config);
        var value = _host.Channel("default", name);
        Assert.Equal(server, value.Server);
        Assert.Equal(bot, value.BotId);
        Assert.Equal(config.Senders, value.Senders);
        Assert.Null(_host.ListeningAgent(name));
        Assert.Throws<ArgumentException>(() => _host.SaveChannel("default", config with { Server = "https://secret@invalid/" }));
        Assert.Throws<ArgumentException>(() => (config with { Senders = [] }).Open());
    }

    [Fact]
    public async Task ChannelRepliesAreScopedDeduplicatedAndHaveNoWorkspaceOrTools()
    {
        using var channel = new FakeChannel();
        var bridge = new ChannelBridge(_host, "default", channel);
        var incoming = new IncomingMessage("telegram", "evt1", "sender", "session", new("room", "thread"), "hello", true);
        await bridge.HandleAsync(incoming, Token);
        await bridge.HandleAsync(incoming, Token);
        Assert.Empty(_loop.Tools);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("AGENTS.md", StringComparison.Ordinal));
        Assert.Equal((incoming.Target, "answer"), Assert.Single(channel.Sent));
        await bridge.HandleAsync(incoming with { EventId = "evt2", SenderId = "other" }, Token);
        Assert.Equal(2, _host.Store.Chats("default").Count);
        Assert.Single(_loop.Input, m => m.Role == Role.User);
    }

    [Fact]
    public async Task CheckpointCannotRaceAnActiveAgent()
    {
        var files = _host.Workspace("default");
        await files.WriteTextAsync("report.md", "original", Token);
        var service = _host.Checkpoints("default");
        var checkpoint = await service.SnapshotAsync("Before edit", Token);
        await files.WriteTextAsync("report.md", "revised", Token);
        var changes = await service.DiffAsync(checkpoint.Id, cancellationToken: Token);
        Assert.Equal("report.md", Assert.Single(changes).Path);
        _loop.Pause = true;
        var chat = _host.CreateChat("default");
        var run = _host.Runtime.Start(chat.Id, "hold");
        await _loop.Started.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(checkpoint.Id, changes, Token));
        Assert.True(_host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        await run.Completion.WaitAsync(Token);
        var recovery = await service.RestoreAsync(checkpoint.Id, changes, Token);
        Assert.True(recovery.IsPreRestore);
        Assert.Equal("original", await files.ReadTextAsync("report.md", Token));
    }

    [Fact]
    public async Task AStoredConnectorCannotStartAutomatically()
    {
        var connector = new Connector("echo", Path.Combine(_root.FullName, "does-not-exist"));
        _host.SaveConnector("default", connector);
        Assert.Single(_host.Connectors("default"));
        var run = _host.Runtime.Start(_host.CreateChat("default").Id, "hello");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.False(_host.IsConnected("default", "echo"));
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("mcp__", StringComparison.Ordinal));
        await _host.RemoveConnectorAsync("default", "echo");
        Assert.Empty(_host.Connectors("default"));
    }

    [Fact]
    public async Task AutomaticMemoryIsOptInAndRunsAfterFiveUserTurns()
    {
        var chat = _host.CreateChat("default");
        for (int i = 0; i < 5; i++)
            await _host.Runtime.Start(chat.Id, "My preference is number " + i).Completion.WaitAsync(Token);
        Assert.Empty(_host.Workspace("default").ListFiles("memory"));
        _host.Store.SetSetting("memory-auto:default", "1");
        var run = _host.Runtime.Start(chat.Id, "I prefer short reports every Tuesday.");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Null(_host.Store.Setting("memory-error:default"));
        Assert.NotEmpty(_host.Workspace("default").ListFiles("memory"));
    }

    [Theory]
    [InlineData("https://user:password@example.org", null)]
    [InlineData("https://example.org?token=redacted", null)]
    [InlineData("http://insecure.example", "MY_KEY")]
    [InlineData("https://example.org", "not-an-env-name")]
    public void RejectsCredentialBearingConfiguration(string url, string? key)
    {
        Assert.Throws<ArgumentException>(() => _host.SaveProvider(new("demo", "Demo", ProviderKind.OpenAI, url, "model", key)));
        Assert.DoesNotContain(_host.Store.Providers(), p => p.Id == "demo");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class ReplyLoop : IAgentLoop
    {
        public IReadOnlyList<ToolDefinition> Tools { get; private set; } = [];
        public IReadOnlyList<ChatMessage> Input { get; private set; } = [];
        public bool Pause { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Tools = request.Tools;
            Input = request.RefreshContext != null
                ? await request.RefreshContext(false, cancellationToken) : request.History;
            Started.TrySetResult();
            if (Pause) await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "answer\n⟦ a headline ⟧"));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([provider.Model]);
    }

    private sealed class FakeChannel : ITextChannel
    {
        public string Name => "telegram";
        public List<(ChannelTarget, string)> Sent { get; } = [];
        public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken cancellationToken)
        {
            Sent.Add((target, text));
            return Task.FromResult<IReadOnlyList<string>>(["123"]);
        }
        public void Dispose() { }
    }
}
