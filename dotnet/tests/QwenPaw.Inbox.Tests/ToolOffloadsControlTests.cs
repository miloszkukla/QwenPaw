using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Inbox.Tests;

public sealed partial class ToolOffloadsControlTests : IAsyncDisposable
{
    private const string Secret = "private-fixture-content";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-active-tools-");
    private readonly ChatSpec _chat = ChatSpec.Create("agent", name: Secret, sessionId: Secret);
    private readonly InboxStore _inbox;
    private readonly PawStore _store;
    private readonly ToolOffloads _tools;
    private readonly Clock _time = new();
    private readonly TaskCompletionSource<ChatMessage> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _test = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    public ToolOffloadsControlTests()
    {
        _test.CancelAfter(TimeSpan.FromSeconds(20));
        _inbox = new(_root.FullName, _time);
        _store = new(_root.FullName);
        _tools = new(_root.FullName, _inbox, _store, _time);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
        internal Action? Deadline { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) return System.CreateTimer(callback, state, dueTime, period);
            Deadline = () => callback(state);
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        internal Action? OnClockRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            OnClockRead?.Invoke();
            return DateTimeOffset.UtcNow;
        }
    }

    private Task<ChatMessage> Start(ChatSpec? chat = null, string runId = "run", string name = "fixture",
        Func<CancellationToken, Task<ChatMessage>>? execute = null, Action<ForegroundTool?>? changed = null,
        CancellationToken? parent = null)
    {
        chat ??= _chat;
        RunInfo run = new(runId, chat.Id, Secret, Secret, RunState.Running, DateTimeOffset.UtcNow);
        ToolCall call = new(Secret, name, Secret);
        ToolBinding binding = new(new(name, Secret, "{}", true), (_, token) =>
            execute == null ? _reply.Task.WaitAsync(token) : execute(token))
        {
            OffloadTimeout = TimeSpan.FromSeconds(8)
        };
        return _tools.InvokeAsync(chat, run, binding, call, changed ?? (_ => { }), parent ?? _test.Token);
    }

    private ActiveToolCall Active() => Assert.Single(_tools.ActiveCalls(_chat.AgentId, _chat.Id));

    private bool Control(ActiveToolCall call, ToolCallAction action) =>
        _tools.Control(call.AgentId, call.RunId, call.Id, action, call.ChatId);

    [Fact]
    public async Task SnapshotUsesMonotonicTimeAndLocalIdentityAndScopesEachDecision()
    {
        _tools.SetAutomatic(_chat.AgentId, true);
        var work = Start();
        var other = Start(_chat with { Id = "sibling" }, name: "https://example.invalid/" + Secret);
        var foreign = Start(ChatSpec.Create("foreign"));
        _time.Advance(TimeSpan.FromMilliseconds(1250));
        var active = Active();
        Assert.Equal("run", active.RunId);
        Assert.True(Guid.TryParseExact(active.Id, "N", out _));
        Assert.Equal("fixture", active.Name);
        Assert.Equal(TimeSpan.FromMilliseconds(1250), active.Elapsed);
        Assert.Equal(TimeSpan.FromMilliseconds(2750), active.MoveRemaining);
        Assert.Equal(ToolCallStatus.Running, active.Status);
        Assert.True(active.CanMove && active.CanKeep && active.CanCancel);
        var sameAgent = _tools.ActiveCalls(_chat.AgentId);
        Assert.Equal(2, sameAgent.Count);
        Assert.Equal("tool", Assert.Single(_tools.ActiveCalls(_chat.AgentId, "sibling")).Name);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(sameAgent));
        Assert.Single(_tools.ActiveCalls("foreign"));
        Assert.Empty(_tools.ActiveCalls("missing"));
        Assert.Empty(_tools.ActiveCalls("foreign", _chat.Id));
        Assert.False(Control(active with { AgentId = "foreign" }, ToolCallAction.Cancel));
        Assert.False(Control(active with { AgentId = "Agent" }, ToolCallAction.Cancel));
        Assert.False(Control(active with { RunId = "different" }, ToolCallAction.Cancel));
        Assert.False(Control(active with { Id = "different" }, ToolCallAction.Cancel));
        Assert.False(Control(active with { ChatId = "sibling" }, ToolCallAction.Cancel));
        Assert.False(Control(active, (ToolCallAction)999));
        Assert.True(Control(active, ToolCallAction.Keep));
        Assert.False(Control(active, ToolCallAction.Keep));
        Assert.False(Active().CanKeep);
        Assert.Equal(ToolCallStatus.Kept, Active().Status);
        Assert.Null(Active().MoveRemaining);
        _time.Advance(TimeSpan.FromSeconds(8));
        Assert.False(Active().CanMove);
        Assert.True(Active().CanCancel);
        Assert.False(Control(active, ToolCallAction.Move));
        Assert.True(Control(active, ToolCallAction.Cancel));
        Assert.True((await work.WaitAsync(_test.Token)).IsError);
        _reply.SetResult(new(Role.Tool, "finished"));
        Assert.All(await Task.WhenAll(other, foreign).WaitAsync(_test.Token), result => Assert.False(result.IsError));
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    [Fact]
    public async Task ListingHasAHardBoundAndDoesNotPublishMalformedIdentifiers()
    {
        var unsafeId = Start(runId: Secret + "/token");
        var unsafeChat = Start(_chat with { Id = new string('a', 129) });
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
        var work = Enumerable.Range(1, 101).Select(index => Start(runId: $"run-{index}")).ToArray();
        Assert.Equal(100, _tools.ActiveCalls(_chat.AgentId).Count);
        Assert.Equal(3, _tools.ActiveCalls(_chat.AgentId, null, 3, out int total).Count);
        Assert.Equal(101, total);
        Assert.Throws<ArgumentOutOfRangeException>(() => _tools.ActiveCalls(_chat.AgentId, limit: 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => _tools.ActiveCalls(_chat.AgentId, limit: 0));
        Assert.Throws<ArgumentException>(() => _tools.ActiveCalls(" "));
        _reply.SetResult(new(Role.Tool, "complete"));
        await Task.WhenAll(work.Append(unsafeId).Append(unsafeChat)).WaitAsync(_test.Token);
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
    }

    [Fact]
    public async Task CancellationIsCooperativeAndNeverCancelsTheChatOrRetriesTheCall()
    {
        using var parent = CancellationTokenSource.CreateLinkedTokenSource(_test.Token);
        _tools.SetAutomatic(_chat.AgentId, true);
        TaskCompletionSource observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;
        var work = Start(execute: async stop =>
        {
            Interlocked.Increment(ref executions);
            using var callback = stop.Register(() => throw new IOException(Secret));
            try { return await _reply.Task.WaitAsync(stop); }
            catch (OperationCanceledException)
            {
                observed.SetResult();
                await _release.Task.WaitAsync(_test.Token);
                throw;
            }
        }, parent: parent.Token);
        var active = Active();
        Assert.True(Control(active, ToolCallAction.Cancel));
        await observed.Task.WaitAsync(_test.Token);
        _time.Deadline!();
        var cancelling = Active();
        Assert.Equal(ToolCallStatus.Cancelling, cancelling.Status);
        Assert.Null(cancelling.MoveRemaining);
        Assert.False(cancelling.CanKeep || cancelling.CanMove || cancelling.CanCancel);
        foreach (var choice in Enum.GetValues<ToolCallAction>()) Assert.False(Control(active, choice));
        Assert.False(_tools.Decide(active.RunId, active.Id, true));
        Assert.False(work.IsCompleted);
        _release.SetResult();
        var result = await work.WaitAsync(_test.Token);
        Assert.True(result.IsError);
        Assert.Equal(Secret, result.ToolCallId);
        Assert.Equal(active.Name, result.ToolName);
        Assert.Contains("owner cancelled", result.Text);
        Assert.DoesNotContain(Secret, result.Text);
        Assert.Equal(1, executions);
        Assert.False(parent.IsCancellationRequested);
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Equal("next", (await Start(execute: _ => Task.FromResult(new ChatMessage(Role.Tool, "next")),
            parent: parent.Token)).Text);
    }

    [Fact]
    public async Task CompletedAndReusedProviderIdsCannotReceiveStaleControls()
    {
        TaskCompletionSource<ChatMessage> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Start(execute: _ => done.Task);
        var original = Active();
        done.SetResult(new(Role.Tool, "first"));
        foreach (var choice in Enum.GetValues<ToolCallAction>()) Assert.False(Control(original, choice));
        Assert.False(_tools.Decide(original.RunId, original.Id, true));
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
        Assert.Equal("first", (await first.WaitAsync(_test.Token)).Text);
        var second = Start();
        Assert.NotEqual(original.Id, Active().Id);
        Assert.False(Control(original, ToolCallAction.Cancel));
        _reply.SetResult(new(Role.Tool, "second"));
        Assert.Equal("second", (await second.WaitAsync(_test.Token)).Text);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    [Fact]
    public async Task AToolThatAlreadyAppliedAnActionCanReportItsActualOutcome()
    {
        var result = new ChatMessage(Role.Tool, "already completed");
        var first = Start(execute: _ => _reply.Task);
        Assert.True(Control(Active(), ToolCallAction.Cancel));
        Assert.Equal(ToolCallStatus.Cancelling, Active().Status);
        _reply.SetResult(result);
        Assert.Same(result, await first.WaitAsync(_test.Token));
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        _reply.TrySetResult(new(Role.Tool, "cleanup"));
        await _tools.DisposeAsync();
        _store.Dispose();
        _inbox.Dispose();
        _test.Dispose();
        _root.Delete(true);
    }
}
