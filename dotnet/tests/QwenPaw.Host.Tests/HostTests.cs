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
