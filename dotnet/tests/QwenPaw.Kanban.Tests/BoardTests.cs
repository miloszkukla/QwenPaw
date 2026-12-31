using Xunit;

namespace QwenPaw.Kanban.Tests;

public class BoardTests
{
    [Fact]
    public async Task AssignmentsAndAllFiveColumnsSurviveRestartWithoutAutoDispatch()
    {
        using var profile = new Profile();
        string id;
        await using (var app = profile.Open())
        {
            var board = app.Board;
            Assert.False(board.DispatchEnabled);
            var draft = board.Create("  Report  ", "Monthly", language: "zh");
            Assert.Equal(KanbanColumn.Backlog, draft.Column);
            Assert.Equal("Report", draft.Title);
            Assert.Equal("zh", draft.Language);
            Assert.Throws<InvalidOperationException>(() => board.Move(draft.Id, KanbanColumn.Todo));
            var card = board.Assign(draft.Id, "main", draft.Revision);
            id = card.Id;
            Assert.Equal(KanbanColumn.Todo, card.Column);
            Assert.Equal(5, board.Columns().Count);
            Assert.Equal(id, Assert.Single(board.Columns()[KanbanColumn.Todo]).Id);
            Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
            Assert.Empty(app.Requests);
            board.EnableDispatch();
        }

        await using var opened = profile.Open();
        var restored = opened.Board.Get(id);
        Assert.Equal("main", restored.Assignee);
        Assert.Equal("Monthly", restored.Description);
        Assert.Equal("zh", restored.Language);
        Assert.False(opened.Board.DispatchEnabled);
        Assert.Empty(opened.Board.DispatchDue(cancellationToken: opened.Token));
        Assert.Empty(opened.Requests);
        var lane = opened.Board.Agents().Single(a => a.AgentId == "main");
        Assert.Equal("Coordinator", lane.Name);
        Assert.Equal(id, Assert.Single(lane.Queue).Id);
        Assert.Null(lane.Running);
        Assert.True(lane.Available);
        var cleared = opened.Board.Assign(id, null);
        Assert.Equal(KanbanColumn.Backlog, cleared.Column);
        Assert.Null(cleared.Assignee);
        Assert.Single(opened.Board.Agents().Single(a => a.AgentId == null).Cards);
    }

    [Fact]
    public async Task StaleEditsAndForgedStatusChangesAreRejected()
    {
        using var profile = new Profile();
        await using var first = profile.Open();
        await using var second = profile.Open();
        var draft = first.Board.Create("Report");
        var revised = second.Board.Edit(draft.Id, "New title", "Body", expectedRevision: draft.Revision);
        Assert.True(revised.Revision > draft.Revision);
        Assert.Throws<InvalidOperationException>(() => first.Board.Assign(draft.Id, "main", draft.Revision));
        Assert.Throws<InvalidOperationException>(() => first.Board.Delete(draft.Id, draft.Revision));
        Assert.Throws<InvalidOperationException>(() => first.Board.Run(draft.Id));
        Assert.Throws<InvalidOperationException>(() => first.Board.Move(draft.Id, KanbanColumn.InProgress));
        Assert.Throws<InvalidOperationException>(() => first.Board.Move(draft.Id, KanbanColumn.Review));
        Assert.Throws<InvalidOperationException>(() => first.Board.Move(draft.Id, KanbanColumn.Done));
        Assert.Throws<KeyNotFoundException>(() => first.Board.Assign(draft.Id, "absent"));
        Assert.Equal("New title", first.Board.Get(draft.Id).Title);
        second.Board.Delete(draft.Id, revised.Revision);
        Assert.Empty(first.Board.List());
        Assert.Throws<KeyNotFoundException>(() => first.Board.Get(draft.Id));
    }

    [Fact]
    public async Task InvalidInputCannotLeavePartiallySavedCards()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        Assert.Throws<ArgumentException>(() => board.Create(" "));
        Assert.Throws<ArgumentException>(() => board.Create("title\nbad"));
        Assert.Throws<ArgumentException>(() => board.Create("Valid", new string('x', 32001)));
        Assert.Throws<KeyNotFoundException>(() => board.Create("Valid", assignee: "unknown"));
        Assert.Throws<InvalidOperationException>(() => board.Create("Valid", dueAt: DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(() => board.DispatchDue(0, app.Token));
        Assert.Empty(board.List());
    }

    [Fact]
    public async Task CompletedWorkRequiresReviewAndCanBeReopened()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        var card = board.Create("Report", "Inspect", "main", language: "zh");
        var running = board.Run(card.Id, card.Revision);
        Assert.Equal(KanbanColumn.InProgress, running.Column);
        Assert.False(board.DispatchEnabled);
        var review = await app.Finished(card.Id);
        Assert.Equal(KanbanColumn.Review, review.Column);
        Assert.Equal("reply to Report", review.Summary);
        Assert.Equal("reply to Report", Assert.Single(board.Result(card.Id)).Text);
        var prompt = Assert.Single(app.Requests).History.Last().Text;
        Assert.Contains("中文", prompt);
        Assert.Throws<InvalidOperationException>(() => board.Edit(card.Id, "Different task", ""));
        Assert.Throws<InvalidOperationException>(() => board.Run(card.Id));
        var done = board.Move(card.Id, KanbanColumn.Done, review.Revision);
        Assert.Equal(KanbanColumn.Done, done.Column);
        Assert.Equal(KanbanColumn.Review, board.Move(card.Id, KanbanColumn.Review).Column);
        board.Delete(card.Id);
        Assert.Empty(board.List());
        Assert.Null(app.Store.GetChat(running.ChatId!));
    }
}
