using QwenPaw.Core;
using QwenPaw.Inbox;
using Xunit;

namespace QwenPaw.Kanban.Tests;

public class ProgressTests
{
    [Fact]
    public async Task WatchStreamsDisplayTextAndFinishesWithAReviewedResult()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var card = board.Run(board.Create("hold", assignee: "main").Id);
        await app.Wait(() => board.Progress(card.Id).Partial?.Contains("partial reply", StringComparison.Ordinal) == true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var snapshots = new List<KanbanProgress>();
        await foreach (var update in board.WatchAsync(card.Id, timeout.Token))
        {
            snapshots.Add(update);
            app.Continue.TrySetResult();
        }
        Assert.Equal(KanbanColumn.InProgress, snapshots[0].Card.Column);
        Assert.Equal("partial reply", snapshots[0].Partial?.Trim());
        Assert.Equal(KanbanColumn.Review, snapshots[^1].Card.Column);
        Assert.DoesNotContain(snapshots, p => p.Partial?.Contains("⟦", StringComparison.Ordinal) == true);
        var visible = Assert.Single(board.Result(card.Id));
        Assert.Equal("reply to hold", visible.Text);
        Assert.Null(visible.Reasoning);
        var original = app.Store.History(card.ChatId!).Last(m => m.Role == Role.Assistant);
        Assert.Contains("⟦private headline⟧", original.Text);
        Assert.Equal("private reasoning", original.Reasoning);
        Assert.Equal(TaskState.Completed, app.Inbox.GetTask("main", card.TaskId!)?.State);
    }

    [Fact]
    public async Task ExactApprovalIsTiedToOneCardRunAndLocalRuntime()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var card = board.Run(board.Create("write", assignee: "main").Id);
        var other = board.Create("different", assignee: "other");
        await app.Wait(() => board.Progress(card.Id).Approval != null);
        var request = board.Approvals()[card.Id];
        Assert.Equal("write_file", request.Call.Name);
        Assert.Equal("write_file", board.Progress(card.Id).ToolName);
        var output = Path.Combine(app.Workspace("main").Root, "output.md");
        Assert.False(File.Exists(output));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        await using (var observer = profile.Open())
        {
            Assert.Equal(KanbanColumn.InProgress, observer.Board.Get(card.Id).Column);
            Assert.Empty(observer.Board.Approvals());
            Assert.False(observer.Board.Decide(card.Id, request, true));
        }
        Assert.False(board.Decide(other.Id, request, true));
        Assert.False(board.Decide(card.Id, request with { RunId = "different" }, true));
        Assert.False(board.Decide(card.Id, request with { Call = request.Call with { Arguments = "{}" } }, true));
        Assert.False(File.Exists(output));
        Assert.True(board.Decide(card.Id, request, true));
        Assert.False(board.Decide(card.Id, request, true));
        Assert.Equal(KanbanColumn.Review, (await app.Finished(card.Id)).Column);
        Assert.Equal("approved", await app.Workspace("main").ReadTextAsync("output.md", stop.Token));
        Assert.Empty(board.Approvals());
        Assert.Empty(app.Inbox.Pending("main"));
        var result = board.Result(card.Id);
        Assert.Contains(result, message => message.Role == Role.Tool && !message.IsError);
        Assert.All(result.SelectMany(m => m.ToolCalls ?? []), call => Assert.Null(call.ThoughtSignature));
    }

    [Fact]
    public async Task DeniedToolAndExpiredCardCannotBeApprovedLater()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var card = board.Run(board.Create("write", assignee: "main").Id);
        await app.Wait(() => board.Approvals().ContainsKey(card.Id));
        var approval = board.Approvals()[card.Id];
        Assert.True(board.Decide(card.Id, approval, false));
        await app.Finished(card.Id);
        Assert.False(board.Decide(card.Id, approval, true));
        Assert.False(File.Exists(Path.Combine(app.Workspace("main").Root, "output.md")));
        Assert.Contains(board.Result(card.Id), m => m.Role == Role.Tool && m.IsError);
        Assert.Empty(app.Inbox.Pending("main"));
    }

    [Fact]
    public async Task DifferentAssignmentsHaveDistinctSessionsAndScopedResults()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var first = board.Run(board.Create("one", assignee: "main").Id);
        await app.Finished(first.Id);
        board.Move(first.Id, KanbanColumn.Backlog);
        board.Edit(first.Id, "two", "");
        board.Assign(first.Id, "other");
        var second = board.Run(first.Id);
        await app.Finished(second.Id);
        Assert.NotEqual(first.ChatId, second.ChatId);
        Assert.NotEqual(first.LastAttempt!.SessionId, second.LastAttempt!.SessionId);
        Assert.Equal("reply to one", Assert.Single(board.Result(first.Id, first.TaskId)).Text);
        Assert.Equal("reply to two", Assert.Single(board.Result(first.Id)).Text);
        Assert.DoesNotContain(app.Requests.Last().History, m => m.Text.Contains("reply to one", StringComparison.Ordinal));
        var separate = board.Create("Private", assignee: "other");
        Assert.Throws<KeyNotFoundException>(() => board.Result(separate.Id, first.TaskId));
        Assert.Empty(board.Result(separate.Id));
        board.Delete(first.Id);
        Assert.Null(app.Store.GetChat(first.ChatId!));
        Assert.Null(app.Store.GetChat(second.ChatId!));
    }

    [Fact]
    public async Task LargeResultsRemainReadableAfterInboxRetentionExpires()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var card = app.Board.Run(app.Board.Create("large", assignee: "main").Id);
        var attempt = card.LastAttempt!;
        var wait = await app.Inbox.WaitAsync("main", attempt.SessionId, [card.TaskId!], timeoutSeconds: 10,
            cancellationToken: app.Token);
        Assert.False(wait.TimedOut);
        Assert.Single(Assert.Single(wait.Tasks).Artifacts);
        Assert.Equal(1, app.Inbox.PurgeExpired(TimeSpan.Zero));
        var restored = app.Board.Get(card.Id);
        Assert.Equal(KanbanColumn.Review, restored.Column);
        Assert.Equal(TaskState.Completed, restored.LastAttempt?.State);
        var result = Assert.Single(app.Board.Result(card.Id));
        Assert.Equal(new string('x', 40000) + "🙂", result.Text);
    }
}
