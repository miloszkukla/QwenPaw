using QwenPaw.Inbox;
using Xunit;

namespace QwenPaw.Kanban.Tests;

public class DispatchTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task DueTimeAgentCapacityAndFifoOrderAreEnforced()
    {
        using var profile = new Profile();
        var clock = new Clock();
        await using var app = profile.Open(clock);
        var board = app.Board;
        var future = board.Create("future", assignee: "main", dueAt: clock.Now.AddHours(1));
        var first = board.Create("hold", assignee: "main");
        var waiting = board.Create("second", assignee: "main");
        var other = board.Create("hold", assignee: "other");

        board.EnableDispatch();
        Assert.Equal(first.Id, Assert.Single(board.DispatchDue(1, app.Token)).Id);
        Assert.Empty(board.DispatchDue(1, app.Token));
        Assert.Equal(other.Id, Assert.Single(board.DispatchDue(2, app.Token)).Id);
        Assert.Empty(board.DispatchDue(2, app.Token));
        Assert.Equal(KanbanColumn.Todo, board.Run(waiting.Id).Column);
        await app.Wait(() => app.Requests.Count == 2);
        var main = board.Agents().Single(a => a.AgentId == "main");
        Assert.Equal(first.Id, main.Running?.Id);
        Assert.Equal([future.Id, waiting.Id], main.Queue.Select(c => c.Id));
        app.Continue.TrySetResult();
        await app.Finished(first.Id);
        await app.Finished(other.Id);
        Assert.Equal(waiting.Id, Assert.Single(board.DispatchDue(2, app.Token)).Id);
        await app.Finished(waiting.Id);
        Assert.Empty(board.DispatchDue(2, app.Token));
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(future.Id, Assert.Single(board.DispatchDue(2, app.Token)).Id);
        Assert.Equal(KanbanColumn.Review, (await app.Finished(future.Id)).Column);
        Assert.Equal(4, app.Requests.Count);
    }

    [Fact]
    public async Task StartingTheSchedulerDoesNotEnableDispatch()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var first = app.Board.Create("hold", assignee: "main");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Token);
        var scheduler = app.Board.RunSchedulerAsync(TimeSpan.FromMilliseconds(20), cancellationToken: stop.Token);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.Board.RunSchedulerAsync(cancellationToken: app.Token));
            Assert.False(app.Board.DispatchEnabled);
            Assert.Empty(app.Requests);
            app.Board.EnableDispatch();
            await app.Wait(() => app.Board.Get(first.Id).Column == KanbanColumn.InProgress);
            app.Board.DisableDispatch();
            var other = app.Board.Create("second", assignee: "other");
            app.Continue.TrySetResult();
            await app.Finished(first.Id);
            Assert.Empty(app.Board.DispatchDue(cancellationToken: app.Token));
            Assert.Equal(KanbanColumn.Todo, app.Board.Get(other.Id).Column);
            Assert.Single(app.Requests);
        }
        finally
        {
            await stop.CancelAsync();
            await scheduler.WaitAsync(TimeSpan.FromSeconds(5), app.Token);
        }
        Assert.False(app.Board.DispatchEnabled);
    }

    [Fact]
    public async Task ConcurrentDesktopAndCliSchedulersStartOnlyOneWorker()
    {
        using var profile = new Profile();
        await using var first = profile.Open();
        await using var second = profile.Open();
        var card = first.Board.Create("hold", assignee: "main");
        first.Board.EnableDispatch();
        second.Board.EnableDispatch();
        var batches = await Task.WhenAll(new[] { first, second }.Select(app => Task.Run(
            () => app.Board.DispatchDue(cancellationToken: app.Token), app.Token)));
        var run = Assert.Single(batches.SelectMany(batch => batch));
        Assert.Equal(card.Id, run.Id);
        await first.Wait(() => first.Requests.Count + second.Requests.Count == 1);
        Assert.Equal(run.TaskId, second.Board.Get(card.Id).TaskId);
        Assert.Single(first.Inbox.Tasks("main").Tasks);
        Assert.Equal(KanbanColumn.InProgress, first.Board.Run(card.Id).Column);
        Assert.Throws<InvalidOperationException>(() => second.Board.Assign(card.Id, "other"));
        Assert.Throws<InvalidOperationException>(() => first.Board.Delete(card.Id));
        Assert.Throws<InvalidOperationException>(() => first.Board.Move(card.Id, KanbanColumn.Done));
        var observer = first.Requests.Count == 0 ? first : second;
        var stopped = await observer.Board.CancelAsync(card.Id, observer.Token);
        Assert.Equal(KanbanColumn.Backlog, stopped.Column);
        Assert.Equal(TaskState.Cancelled, stopped.LastAttempt?.State);
        await first.Wait(() => first.Runtime.Active.Count == 0 && second.Runtime.Active.Count == 0);
        Assert.Empty(observer.Board.DispatchDue(cancellationToken: observer.Token));
    }

    [Fact]
    public async Task MissingAgentAndFailedTaskDoNotEnterAnAutomaticRetryLoop()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var missing = board.Create("work", assignee: "other");
        app.Store.DeleteAgent("other");
        board.EnableDispatch();
        Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
        Assert.NotNull(board.Get(missing.Id).Error);
        Assert.False(board.Agents().Single(a => a.AgentId == "other").Available);

        var failed = board.Create("fail", assignee: "main");
        Assert.Single(board.DispatchDue(cancellationToken: app.Token));
        var held = await app.Finished(failed.Id);
        Assert.Equal(TaskState.Failed, held.LastAttempt?.State);
        Assert.Equal(KanbanColumn.Todo, held.Column);
        Assert.NotNull(held.Error);
        Assert.DoesNotContain("private provider error", held.Error);
        Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
        board.Edit(held.Id, "fixed", "");
        Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
        board.Move(held.Id, KanbanColumn.Todo);
        var retry = Assert.Single(board.DispatchDue(cancellationToken: app.Token));
        Assert.NotEqual(held.TaskId, retry.TaskId);
        Assert.NotEqual(held.ChatId, retry.ChatId);
        var complete = await app.Finished(held.Id);
        Assert.Equal(2, complete.Attempts.Length);
        Assert.Equal(KanbanColumn.Review, complete.Column);
    }

    [Fact]
    public async Task RemoteCancellationDoesNotOverlapTheNextAssignment()
    {
        using var profile = new Profile();
        await using var owner = profile.Open();
        await using var observer = profile.Open();
        var active = owner.Board.Run(owner.Board.Create("drain", assignee: "main").Id);
        var next = owner.Board.Create("next", assignee: "main");
        await owner.Wait(() => owner.Board.Progress(active.Id).Partial == "started");
        try
        {
            observer.Board.EnableDispatch();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                observer.Board.CancelAsync(active.Id, observer.Token, active.Revision - 1));
            var cancelled = await observer.Board.CancelAsync(active.Id, observer.Token, active.Revision);
            Assert.Equal(KanbanColumn.Backlog, cancelled.Column);
            Assert.Empty(observer.Board.DispatchDue(cancellationToken: observer.Token));
            Assert.Equal(KanbanColumn.Todo, observer.Board.Run(next.Id).Column);
            Assert.Empty(observer.Requests);
        }
        finally { owner.Continue.TrySetResult(); }
        await owner.Wait(() => owner.Runtime.Active.Count == 0);
        Assert.Equal(next.Id, Assert.Single(observer.Board.DispatchDue(cancellationToken: observer.Token)).Id);
        await observer.Finished(next.Id);
    }
}
