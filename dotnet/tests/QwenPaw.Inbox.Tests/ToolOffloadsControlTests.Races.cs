using QwenPaw.Core;

namespace QwenPaw.Inbox.Tests;

public sealed partial class ToolOffloadsControlTests
{
    [Fact]
    public async Task CancellationAtTheFirstNotificationPreventsExecution()
    {
        int calls = 0;
        var answer = await Start(execute: _ =>
        {
            calls++;
            return _reply.Task;
        }, changed: current =>
        {
            if (current != null) Assert.True(Control(Active(), ToolCallAction.Cancel));
        });
        Assert.True(answer.IsError);
        Assert.Equal(0, calls);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
    }

    [Fact]
    public async Task ReservationBlocksFurtherControlsButCompletionBeforeTransferNeedsNoReceipt()
    {
        var answer = await Start(execute: _ => Task.FromResult(new ChatMessage(Role.Tool, "complete")), changed: current =>
        {
            if (current == null) return;
            Assert.True(Control(Active(), ToolCallAction.Move));
            var moving = Active();
            Assert.Equal(ToolCallStatus.Moving, moving.Status);
            Assert.False(moving.CanKeep || moving.CanCancel || moving.CanMove);
            Assert.Null(moving.MoveRemaining);
            foreach (var choice in Enum.GetValues<ToolCallAction>()) Assert.False(Control(moving, choice));
        });
        Assert.Equal("complete", answer.Text);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
    }

    [Fact]
    public async Task ChatWaitIncludesTheTransferWhileTheJournalIsBeingWritten()
    {
        Task? wait = null;
        var work = Start();
        var original = Active();
        _time.OnClockRead = () =>
        {
            _time.OnClockRead = null;
            wait = _tools.WaitAsync(_chat.Id, _test.Token);
            Assert.Equal(ToolCallStatus.Moving, Active().Status);
            Assert.False(Control(original, ToolCallAction.Cancel));
        };
        Assert.True(Control(original, ToolCallAction.Move));
        await work.WaitAsync(_test.Token);
        Assert.NotNull(wait);
        Assert.False(wait.IsCompleted);
        _reply.SetResult(new(Role.Tool, "finished"));
        await wait.WaitAsync(_test.Token);
        Assert.Equal(TaskState.Completed, Assert.Single(_inbox.Tasks(_chat.AgentId).Tasks).State);
    }

    [Fact]
    public async Task ConcurrentOwnersCannotBothCancelAndTransferOneInvocation()
    {
        int moved = 0;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ChatMessage> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = Start(execute: token => answer.Task.WaitAsync(token));
            var call = Active();
            async Task<bool> Send(ToolCallAction action)
            {
                await release.Task.WaitAsync(_test.Token);
                return Control(call, action);
            }
            var cancel = Send(ToolCallAction.Cancel);
            var move = Send(ToolCallAction.Move);
            release.SetResult();
            await Task.WhenAll(move, cancel).WaitAsync(_test.Token);
            Assert.NotEqual(await cancel, await move);
            var result = await work.WaitAsync(_test.Token);
            Assert.Equal(await cancel, result.IsError);
            if (await move)
            {
                moved++;
                Assert.Contains("background task", result.Text);
            }
            Assert.False(Control(call, ToolCallAction.Cancel));
            answer.SetResult(new(Role.Tool, "done"));
            await _tools.WaitAsync(_chat.Id, _test.Token);
        }
        var tasks = _inbox.Tasks(_chat.AgentId).Tasks;
        Assert.Equal(moved, tasks.Count);
        Assert.All(tasks, job => Assert.Equal(TaskState.Completed, job.State));
    }

    [Fact]
    public async Task FullAgentFallsBackToKeptAndAllowsLaterMoveWithoutLimitingOtherAgents()
    {
        TaskCompletionSource<ChatMessage> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        for (int index = 0; index < 8; index++)
        {
            var chat = _chat with { Id = $"worker-{index}" };
            var work = index == 0 ? Start(chat, execute: stop => first.Task.WaitAsync(stop)) : Start(chat);
            var active = Assert.Single(_tools.ActiveCalls(_chat.AgentId, chat.Id));
            Assert.True(Control(active, ToolCallAction.Move));
            await work.WaitAsync(_test.Token);
        }
        _tools.SetAutomatic(_chat.AgentId, true);
        TaskCompletionSource kept = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Start(changed: pending =>
        {
            if (pending is { MoveAt: null }) kept.TrySetResult();
        });
        Assert.False(Active().CanMove);
        Assert.False(Control(Active(), ToolCallAction.Move));
        _time.Deadline!();
        await kept.Task.WaitAsync(_test.Token);
        var held = Active();
        Assert.Equal(ToolCallStatus.Kept, held.Status);
        Assert.True(held.CanCancel);
        Assert.False(held.CanKeep || held.CanMove);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(8, _inbox.Tasks(_chat.AgentId).Tasks.Count);

        var other = ChatSpec.Create("other");
        var foreign = Start(other);
        var target = Assert.Single(_tools.ActiveCalls(other.AgentId));
        Assert.True(Control(target, ToolCallAction.Move));
        await foreign.WaitAsync(_test.Token);
        first.SetResult(new(Role.Tool, "done"));
        await _tools.WaitAsync("worker-0", _test.Token);
        Assert.True(Active().CanMove);
        Assert.True(Control(held, ToolCallAction.Move));
        await waiting.WaitAsync(_test.Token);
        Assert.Equal(9, _inbox.Tasks(_chat.AgentId).Tasks.Count);
        Assert.Single(_inbox.Tasks(other.AgentId).Tasks);
        _reply.SetResult(new(Role.Tool, "finished"));
        await _tools.WaitAsync(_chat.Id, _test.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatCancellationOrShutdownStillWinsWhileOwnerCancellationIsPending(bool shutdown)
    {
        using var parent = CancellationTokenSource.CreateLinkedTokenSource(_test.Token);
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Start(execute: async stop =>
        {
            try { return await _reply.Task.WaitAsync(stop); }
            catch (OperationCanceledException)
            {
                stopping.SetResult();
                await _release.Task.WaitAsync(_test.Token);
                throw;
            }
        }, parent: parent.Token);
        var call = Active();
        Assert.True(Control(call, ToolCallAction.Cancel));
        await stopping.Task.WaitAsync(_test.Token);
        Task? first = null, second = null;
        if (shutdown)
        {
            first = _tools.DisposeAsync().AsTask();
            second = _tools.DisposeAsync().AsTask();
            Assert.False(first.IsCompleted || second.IsCompleted);
        }
        else await parent.CancelAsync();
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
        Assert.False(Control(call, ToolCallAction.Move));
        _release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(_test.Token));
        if (shutdown) await Task.WhenAll(first!, second!).WaitAsync(_test.Token);
        Assert.Empty(_inbox.Tasks(_chat.AgentId).Tasks);
    }

    [Fact]
    public async Task ATimeoutWithoutAnOwnerCancellationIsNotConvertedToAnOwnerDecision()
    {
        var work = Start(execute: _ => Task.FromException<ChatMessage>(new OperationCanceledException("transport")));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Equal("transport", error.Message);
        Assert.Empty(_tools.ActiveCalls(_chat.AgentId));
    }
}
