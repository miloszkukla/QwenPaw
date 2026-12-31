using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed class DesktopTaskTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ToolDefinition Definition = new("computer_use", "Desktop", "{}", RequiresApproval: true);
    private static readonly ProviderProfile Provider = new("test", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "vision");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-desktop-run-");
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly LocalTool _tool = new();
    private readonly Model _model = new();

    public DesktopTaskTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(Provider);
        _store.SaveProvider(Provider with { Id = "fallback" });
        _store.SaveAgent(new("main", "Main", "Private agent instructions", Provider.Id, FallbackProviderId: "fallback"));
        _store.SaveChat(_chat);
        _store.Append(_chat.Id, new(Role.User, "Other private task"));
        _runtime = new(_root.FullName, _store, _model, _ => throw new InvalidOperationException("No workspace"));
    }

    private LiveRun Start() => _runtime.StartDesktopTask(_chat, Provider, "Summarize this window", Definition, (_, _) => _tool);

    [Fact]
    public async Task PrivateTaskKeepsOnlyPromptAnswerAndChargesAndSendsOnlyTheLatestObservation()
    {
        var run = Start();
        var result = await run.Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(2, _tool.Reviews);
        Assert.Equal(2, _tool.Actions);
        Assert.True(_tool.Disposed);
        Assert.Equal(["Other private task", "Summarize this window", "The window is ready."],
            _store.History(_chat.Id).Select(m => m.Text));
        Assert.All(_store.History(_chat.Id), m =>
        {
            Assert.Null(m.Reasoning);
            Assert.Null(m.ToolCalls);
            Assert.Null(m.Attachments);
        });
        Assert.Equal(new TokenUsage(100, 8), _store.GetRun(result.Id)!.Usage);
        Assert.All(result.UsageSlices!, s => Assert.Equal("computer-use", s.Purpose));
        Assert.Equal(2, _model.Request!.History.Count);
        Assert.Single(_model.Request.Tools);
        Assert.Null(_model.Request.Fallback);
        Assert.DoesNotContain(_model.Request.History, m => m.Text.Contains("private", StringComparison.OrdinalIgnoreCase));
        var last = _model.Latest!;
        Assert.Equal("[Earlier desktop observation]", last[3].Text);
        Assert.Null(last[3].Attachments);
        Assert.Equal("Sensitive screen 2", last[^1].Text);
        Assert.Equal("AQID", Assert.Single(ToolMedia.Project(last, ProviderKind.Codex)[^1].Attachments!).DataBase64);
    }

    [Fact]
    public async Task DeclineStopsImmediatelyWithoutSendingInputOrOfferingAnApiApproval()
    {
        _tool.Allow = false;
        var run = Start();
        await foreach (var frame in run.WatchAsync(Token)) Assert.Null(frame.Approval);
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        Assert.True(_tool.Disposed);
        Assert.Equal(1, _tool.Reviews);
        Assert.Equal(0, _tool.Actions);
        Assert.Equal(2, _store.History(_chat.Id).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationWhileReviewingPreventsExecutionAndDisposesTheConnection(bool stop)
    {
        _tool.Pause = true;
        var run = Start();
        await _tool.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        if (stop) Assert.True(_runtime.Stop(_chat.Id, run.Snapshot.Info.Id));
        else
        {
            _store.SaveProvider(Provider with { BaseUrl = "https://changed.invalid" });
            _tool.Continue.SetResult();
        }
        var result = await run.Completion.WaitAsync(Token);
        Assert.Equal(stop ? RunState.Cancelled : RunState.Failed, result.State);
        Assert.True(_tool.Disposed);
        Assert.Equal(0, _tool.Actions);
        Assert.Equal(2, _store.History(_chat.Id).Count);
    }

    [Fact]
    public async Task HelperFailureDoesNotLeakItsDiagnosticsIntoRunHistory()
    {
        _tool.Fail = true;
        var result = await Start().Completion.WaitAsync(Token);
        Assert.Equal(RunState.Failed, result.State);
        Assert.DoesNotContain("private", _store.GetRun(result.Id)!.Error);
        Assert.True(_tool.Disposed);
        Assert.Equal(1, _tool.Actions);
        Assert.Equal(2, _store.History(_chat.Id).Count);
    }

    [Fact]
    public void RemoteScopeProviderSubstitutionAndDisabledToolsFailBeforeStartingTheTurn()
    {
        var remote = ChatSpec.Create("main", channel: "telegram", source: "channel");
        _store.SaveChat(remote);
        Assert.Throws<InvalidOperationException>(() =>
            _runtime.StartDesktopTask(remote, Provider, "Task", Definition, (_, _) => _tool));
        Assert.Throws<InvalidOperationException>(() => _runtime.StartDesktopTask(_chat,
            Provider with { Model = "other" }, "Task", Definition, (_, _) => _tool));
        Assert.Throws<ArgumentException>(() =>
            _runtime.StartDesktopTask(_chat, Provider, "/goal Task", Definition, (_, _) => _tool));
        Assert.Throws<ArgumentException>(() => _runtime.StartDesktopTask(_chat, Provider, "Task",
            Definition with { RequiresApproval = false }, (_, _) => _tool));
        _store.SaveAgent(_store.Agents().Single() with { DisabledTools = [Definition.Name] });
        Assert.Throws<InvalidOperationException>(Start);
        Assert.Single(_store.History(_chat.Id));
        Assert.Empty(_store.History(remote.Id));
        Assert.Empty(_store.Runs(_chat.Id));
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _store.Dispose();
        _root.Delete(true);
    }

    private sealed class LocalTool : IDesktopTool
    {
        public bool Allow = true, Disposed, Pause, Fail;
        public int Reviews, Actions;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> ConfirmAsync(ToolCall action, CancellationToken token)
        {
            Reviews++;
            Ready.TrySetResult();
            if (Pause) await Continue.Task.WaitAsync(token);
            return Allow;
        }

        public Task<ChatMessage> InvokeAsync(ToolCall action, CancellationToken token)
        {
            Actions++;
            if (Fail) throw new IOException("private helper details");
            return Task.FromResult(new ChatMessage(Role.Tool, "Sensitive screen " + Actions,
                Attachments: [new("screen", "image/png", "AQID")]));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Model : IAgentLoop
    {
        public TurnRequest? Request;
        public IReadOnlyList<ChatMessage>? Latest;

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Request = request;
            foreach (var id in new[] { "first", "second" })
            {
                var call = new ToolCall(id, Definition.Name, """{"action":"observe_window","window_id":"7"}""");
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "private preamble", [call]));
                yield return new(TurnEventKind.Message, Message: await execute(call, cancellationToken));
                yield return new(TurnEventKind.Usage, Usage: new(50, 4));
                Latest = await request.RefreshContext!(false, cancellationToken);
            }
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "The window is ready.", Reasoning: "private"));
        }
    }
}
