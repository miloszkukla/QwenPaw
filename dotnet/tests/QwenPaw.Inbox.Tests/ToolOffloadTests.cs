using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Inbox.Tests;

public sealed class ToolOffloadTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-tool-tasks-");
    private readonly ChatSpec _chat = ChatSpec.Create("agent");
    private readonly ToolCall _call = new("id", "execute_shell_command", """{"command":"example","timeout":8}""");
    private readonly InboxStore _inbox;
    private readonly PawStore _store;
    private readonly ToolOffloads _tools;
    private readonly Clock _time = new();
    private readonly TaskCompletionSource<ChatMessage> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private int _calls;
    private ForegroundTool? _pending;

    public ToolOffloadTests()
    {
        _timeout.CancelAfter(TimeSpan.FromSeconds(20));
        _inbox = new(_root.FullName);
        _store = new(_root.FullName);
        _tools = new(_root.FullName, _inbox, _store, _time);
    }

    private sealed class Clock : TimeProvider
    {
        internal Action? Fire { get; private set; }
        internal TimeSpan Scheduled { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) return System.CreateTimer(callback, state, dueTime, period);
            Scheduled = dueTime;
            Fire = () => callback(state);
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken token)
    {
        Interlocked.Increment(ref _calls);
        try { return await _reply.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _stopped.TrySetResult();
            throw;
        }
    }

    private Task<ChatMessage> Start(CancellationToken token)
    {
        RunInfo run = new("run", _chat.Id, "test", "test", RunState.Running, DateTimeOffset.UtcNow);
        ToolBinding binding = new(new(_call.Name, "shell", "{}", true), ExecuteAsync)
        {
            OffloadTimeout = TimeSpan.FromSeconds(60)
        };
        return _tools.InvokeAsync(_chat, run, binding, _call, pending => Volatile.Write(ref _pending, pending), token);
    }

    private async Task<TaskRecord> MoveAsync(CancellationToken token)
    {
        var started = Start(token);
        var pending = Assert.IsType<ForegroundTool>(_pending);
        Assert.False(_tools.Decide("another-run", pending.Id, true));
        Assert.False(_tools.Decide(pending.RunId, "another-call", true));
        Assert.True(_tools.Decide(pending.RunId, pending.Id, true));
        var result = await started.WaitAsync(_timeout.Token);
        Assert.Null(_pending);
        Assert.False(_tools.Decide(pending.RunId, pending.Id, true));
        var task = Assert.Single(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Contains(task.TaskId, result.Text);
        Assert.DoesNotContain("example", JsonSerializer.Serialize(task));
        Assert.True(ToolOffloads.IsTool(task));
        Assert.Equal(TaskState.Running, task.State);
        Assert.Equal(1, _calls);
        return task;
    }

    [Fact]
    public async Task DefaultKeepsToolInForegroundWithoutCreatingARecord()
    {
        Assert.False(_tools.Automatic(_chat.AgentId));
        Assert.Null(_tools.ResultTool(_chat, false));
        var request = Start(_timeout.Token);
        Assert.Null(Assert.IsType<ForegroundTool>(_pending).MoveAt);
        Assert.Null(_time.Fire);
        var answer = new ChatMessage(Role.Tool, "complete");
        _reply.SetResult(answer);
        Assert.Same(answer, await request.WaitAsync(_timeout.Token));
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Null(_pending);
    }

    [Fact]
    public async Task AutomaticUsesHalfOfThisCallsTimeoutAndNeverReplaysTheRequest()
    {
        _tools.SetAutomatic(_chat.AgentId, true);
        Assert.False(_tools.Automatic("other"));
        var request = Start(_timeout.Token);
        Assert.NotNull(_pending?.MoveAt);
        Assert.Equal(TimeSpan.FromSeconds(4), _time.Scheduled);
        _time.Fire!();
        var result = await request.WaitAsync(_timeout.Token);
        var job = Assert.Single(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Contains(job.TaskId, result.Text);
        Assert.True(job.TimeoutSeconds <= 8);
        _reply.SetResult(new(Role.Tool, "result"));
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        Assert.Equal("result", _tools.ReadResult(_chat, job.TaskId));
        Assert.Equal(1, _calls);
        using var reopened = new PawStore(_root.FullName);
        Assert.Equal("1", reopened.Setting("tool-offload:agent"));
    }

    [Fact]
    public async Task KeepOverridesAutoWithoutPreventingALaterExplicitMove()
    {
        _tools.SetAutomatic(_chat.AgentId, true);
        var request = Start(_timeout.Token);
        var pending = _pending!;
        Assert.True(_tools.Decide(pending.RunId, pending.Id, false));
        _time.Fire!();
        while (Volatile.Read(ref _pending)?.MoveAt != null) await Task.Delay(1, _timeout.Token);
        Assert.False(request.IsCompleted);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.True(_tools.Decide(pending.RunId, pending.Id, true));
        await request.WaitAsync(_timeout.Token);
        Assert.Single(_inbox.Tasks(_chat.AgentId).Tasks);
        _reply.SetResult(new(Role.Tool, "finished"));
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task CancellationBeforeMoveStopsExecutionWithoutAReceipt()
    {
        using var cancel = new CancellationTokenSource();
        var request = Start(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.True(_stopped.Task.IsCompleted);
        Assert.Null(_pending);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    [Fact]
    public async Task TransferPreservesWorkspaceLeaseAndOutlivesTheParent()
    {
        using var parent = new CancellationTokenSource();
        var task = await MoveAsync(parent.Token);
        await parent.CancelAsync();
        Assert.True(_inbox.HasToolTask(_chat, runningOnly: true));
        Assert.Throws<InvalidOperationException>(() => WorkspaceLease.Acquire(_root.FullName, _chat.AgentId, true));
        _reply.SetResult(new(Role.Tool, "result body"));
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        using var guard = WorkspaceLease.Acquire(_root.FullName, _chat.AgentId, true);
        Assert.False(_stopped.Task.IsCompleted);
        Assert.False(_inbox.HasToolTask(_chat, runningOnly: true));
        Assert.True(_inbox.HasToolTask(_chat));
        Assert.Equal("result body", _tools.ReadResult(_chat, task.TaskId));
        var notice = Assert.Single(_inbox.Query(_chat.AgentId).Events);
        Assert.DoesNotContain("result body", notice.Body);
        Assert.Null(task.RunId);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task CancellationFromAnotherHostWinsAndIsObservedByTheWorker()
    {
        var job = await MoveAsync(_timeout.Token);
        using var other = new InboxStore(_root.FullName);
        Assert.Equal(0, other.ReconcileRunning());
        other.Cancel(_chat.AgentId, _chat.SessionId, job.TaskId, CancelPolicy.RequestCancel);
        await _stopped.Task.WaitAsync(_timeout.Token);
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        Assert.Equal(TaskState.Cancelled, _inbox.GetTask(_chat.AgentId, job.TaskId)!.State);
        Assert.Single(other.Query(_chat.AgentId).Events);
    }

    [Fact]
    public async Task ShutdownCancelsTheOperationAndRecordsAFinalState()
    {
        var job = await MoveAsync(_timeout.Token);
        await _tools.DisposeAsync();
        Assert.True(_stopped.Task.IsCompleted);
        Assert.Equal(TaskState.Cancelled, _inbox.GetTask(_chat.AgentId, job.TaskId)!.State);
        Assert.Single(_inbox.Query(_chat.AgentId).Events);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Start(_timeout.Token));
    }

    [Fact]
    public async Task TransportExceptionIsNeverPersistedOrPublished()
    {
        var job = await MoveAsync(_timeout.Token);
        _reply.SetException(new IOException("sensitive-test-url"));
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        var failed = _inbox.GetTask(_chat.AgentId, job.TaskId)!;
        Assert.Equal(TaskState.Failed, failed.State);
        Assert.DoesNotContain("sensitive-test-url", JsonSerializer.Serialize(failed));
        Assert.DoesNotContain("sensitive-test-url", _tools.ReadResult(_chat, job.TaskId));
        Assert.DoesNotContain("sensitive-test-url", Assert.Single(_inbox.Query(_chat.AgentId).Events).Body);
    }

    [Fact]
    public async Task OnlyTheOriginatingChatCanReadUnicodePagesEvenWithASharedSessionId()
    {
        var job = await MoveAsync(_timeout.Token);
        var denied = new[]
        {
            _chat with { Id = "other" }, _chat with { SessionId = "other" }, _chat with { UserId = "other" },
            _chat with { AgentId = "other" }, _chat with { Channel = "other" }
        };
        var tool = _tools.ResultTool(_chat, false)!;
        var check = new ToolCall("query", tool.Definition.Name, JsonSerializer.Serialize(new { task_id = job.TaskId }));
        Assert.Contains("Still running", (await tool.Execute(check, _timeout.Token)).Text);
        var text = "a" + string.Concat(Enumerable.Repeat("😀数据", 4600));
        _reply.SetResult(new(Role.Tool, text));
        await _tools.WaitAsync(_chat.Id, _timeout.Token);
        Assert.Single(_inbox.GetTask(_chat.AgentId, job.TaskId)!.Artifacts);
        foreach (var other in denied)
        {
            Assert.Null(_tools.ResultTool(other, false));
            Assert.Throws<InvalidOperationException>(() => _tools.ReadResult(other, job.TaskId));
            Assert.True((await _tools.ResultTool(other, true)!.Execute(check, _timeout.Token)).IsError);
        }
        int offset = 0;
        var recovered = new StringBuilder();
        while (true)
        {
            var call = check with { Arguments = JsonSerializer.Serialize(new { task_id = job.TaskId, offset }) };
            var page = await tool.Execute(call, _timeout.Token);
            Assert.False(page.IsError);
            using var json = JsonDocument.Parse(page.Text);
            var part = json.RootElement.GetProperty("text").GetString()!;
            Assert.InRange(Encoding.UTF8.GetByteCount(part), 1, 8192);
            recovered.Append(part);
            var next = json.RootElement.GetProperty("next_offset");
            if (next.ValueKind == JsonValueKind.Null) break;
            offset = next.GetInt32();
            Assert.Equal(recovered.Length, offset);
        }
        Assert.Equal(text, recovered.ToString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"task_id":"a","offset":-1}""")]
    [InlineData("""{"task_id":"a","wait_seconds":17}""")]
    [InlineData("""{"task_id":"a","path":"other"}""")]
    public async Task InvalidReadsFailLocally(string json)
    {
        var binding = _tools.ResultTool(_chat, true)!;
        var result = await binding.Execute(new("call", binding.Definition.Name, json), _timeout.Token);
        Assert.True(result.IsError);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    public async ValueTask DisposeAsync()
    {
        await _tools.DisposeAsync();
        _store.Dispose();
        _inbox.Dispose();
        _timeout.Dispose();
        _root.Delete(true);
    }
}
