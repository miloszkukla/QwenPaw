using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed class ChatReasoningTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static TimeSpan Deadline => TimeSpan.FromSeconds(15);
    private static readonly RunOptions NoTools = new(EnableTools: false, IncludeWorkspace: false);
    private static readonly ProviderProfile Main = new("main-model", "Main", ProviderKind.Responses,
        "https://offline.invalid/v1", "gpt-6.3-astra", ReasoningEffort: "max", ServiceTier: "fast", TopP: 0.8);
    private static readonly ProviderProfile Backup = new("backup", "Backup", ProviderKind.OpenAI,
        "https://other.invalid/v1", "gpt-6.3-astra", ReasoningEffort: "medium", ServiceTier: "default");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-runtime-reasoning-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main", "Private");
    private readonly RecordingLoop _model = new();
    private readonly PawRuntime _runtime;

    public ChatReasoningTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(Main);
        _store.SaveProvider(Backup);
        _store.SaveAgent(new("main", "Main", "Fixture", Main.Id, FallbackProviderId: Backup.Id));
        _store.SaveChat(_chat);
        _runtime = Runtime(_store);
    }

    private PawRuntime Runtime(PawStore store) => new(_root.FullName, store, _model,
        _ => throw new InvalidOperationException("The fixture must never open a workspace."));

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    private async Task<TurnRequest> RequestAsync(ChatSpec chat)
    {
        int initial = _model.Requests.Count;
        var turn = _runtime.Start(chat.Id, "Synthetic question", options: NoTools);
        var result = await turn.Completion.WaitAsync(Deadline, Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(initial + 1, _model.Requests.Count);
        return _model.Requests[^1];
    }

    [Fact]
    public async Task EachTransportGetsOnlyItsOwnOverrideAndPinnedModelsDisableFallback()
    {
        var pinned = _runtime.SetChatProvider(_chat, Backup);
        pinned = _runtime.SetChatReasoning(pinned, Backup, "high");
        var first = await RequestAsync(pinned);
        Assert.Equal(Backup with { ReasoningEffort = "high" }, first.Provider);
        Assert.Null(first.Fallback);
        var current = _runtime.SetChatProvider(pinned, null);
        current = _runtime.SetChatReasoning(current, Main, "low");
        var next = await RequestAsync(current);
        Assert.Equal(Main with { ReasoningEffort = "low" }, next.Provider);
        Assert.Equal(Backup with { ReasoningEffort = "high" }, next.Fallback);
        Assert.Null(current.ProviderId);

        var unrelated = ChatSpec.Create("main", "Other session");
        _store.SaveChat(unrelated);
        var other = await RequestAsync(unrelated);
        Assert.Equal(Main, other.Provider);
        Assert.Equal(Backup, other.Fallback);
        var reset = _runtime.SetChatReasoning(current, Main, null);
        var restored = await RequestAsync(reset);
        Assert.Equal(Main, restored.Provider);
        Assert.Equal(Backup with { ReasoningEffort = "high" }, restored.Fallback);
        Assert.Equal([Main, Backup], _store.Providers());
    }

    [Fact]
    public async Task ReplacingAModelUnderTheSameIdRecomputesTheNextTurn()
    {
        var selected = _runtime.SetChatReasoning(_chat, Main, "high");
        Assert.Equal("high", (await RequestAsync(selected)).Provider.ReasoningEffort);
        var replacement = Main with { Model = "other", ReasoningEffort = "low" };
        _store.SaveProvider(replacement);
        Assert.Equal(replacement, (await RequestAsync(selected)).Provider);
        selected = _runtime.SetChatReasoning(selected, replacement, "medium");
        Assert.Equal("medium", (await RequestAsync(selected)).Provider.ReasoningEffort);
        _store.SaveProvider(Main);
        Assert.Equal(Main with { ReasoningEffort = "high" }, (await RequestAsync(selected)).Provider);
    }

    [Fact]
    public async Task ActiveTurnRejectsAnEditAndResetWithoutChangingTheInFlightSnapshot()
    {
        var selected = _runtime.SetChatReasoning(_chat, Main, "high");
        _model.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = _runtime.Start(_chat.Id, "Keep this turn open", options: NoTools);
        try
        {
            await _model.Entered.Task.WaitAsync(Deadline, Token);
            Assert.Throws<ChatBusyException>(() => _runtime.SetChatReasoning(selected, Main, "low"));
            Assert.Throws<ChatBusyException>(() => _runtime.SetChatReasoning(selected, Main, null));
            Assert.Equal("high", Assert.Single(_model.Requests).Provider.ReasoningEffort);
            Assert.Equal("high", ChatReasoning.Preference(_store.GetChat(_chat.Id)!, Main));
        }
        finally { _model.Hold.SetResult(); }
        Assert.Equal(RunState.Completed, (await turn.Completion.WaitAsync(Deadline, Token)).State);
        var saved = _runtime.SetChatReasoning(selected, Main, "low");
        Assert.Equal("low", (await RequestAsync(saved)).Provider.ReasoningEffort);
    }

    [Fact]
    public async Task IdleReservationCoversTheWindowBeforeAnActiveRunHasBeenWritten()
    {
        using var second = new PawStore(_root.FullName);
        await using var other = Runtime(second);
        using (_runtime.ReserveIdle(_chat.Id))
        {
            Assert.False(second.HasActiveRun(_chat.Id));
            Assert.Throws<ChatBusyException>(() => other.SetChatReasoning(_chat, Main, "high"));
        }
        var saved = other.SetChatReasoning(_chat, Main, "low");
        Assert.Equal(saved, _store.GetChat(_chat.Id));
        Assert.Empty(_model.Requests);
    }

    [Fact]
    public async Task DedicatedWorkflowsReceiveTheirOwnUnmodifiedProfile()
    {
        var selected = _runtime.SetChatReasoning(_chat, Main, "high");
        ProviderProfile? seen = null;
        var run = _runtime.StartWorkflow(selected.Id, "fixture", NoTools, (turn, _) =>
        {
            seen = turn.Provider;
            return Task.FromResult("done");
        });
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Deadline, Token)).State);
        Assert.Equal(Main, seen);
        Assert.Empty(_model.Requests);
        Assert.Equal("high", ChatReasoning.Preference(_store.GetChat(_chat.Id)!, Main));
    }

    private sealed class RecordingLoop : IAgentLoop
    {
        internal List<TurnRequest> Requests { get; } = [];
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Hold { get; set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An offline preference edit must not discover models.");

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Entered.TrySetResult();
            if (Hold != null) await Hold.Task.WaitAsync(Deadline, cancellationToken);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "Synthetic reply"));
        }
    }
}
