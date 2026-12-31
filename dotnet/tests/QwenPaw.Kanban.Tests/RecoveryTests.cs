using System.Text.Json.Nodes;
using QwenPaw.Core;
using QwenPaw.Inbox;
using Xunit;

namespace QwenPaw.Kanban.Tests;

public class RecoveryTests
{
    private const string Key = "kanban:board:v1";

    [Fact]
    public async Task RecoverAcceptedSubmissionBeforeItsTaskIdWasSavedWithoutReplaying()
    {
        using var profile = new Profile();
        await using var owner = profile.Open();
        var card = owner.Board.Run(owner.Board.Create("hold", assignee: "main").Id);
        await owner.Wait(() => !owner.Requests.IsEmpty);
        var journal = JsonNode.Parse(owner.Store.Setting(Key)!)!;
        var reservation = journal[0]!["Attempts"]![0]!;
        reservation["TaskId"] = null;
        reservation["RunId"] = null;
        owner.Store.SetSetting(Key, journal.ToJsonString());

        await using var second = profile.Open();
        var restored = second.Board.Get(card.Id);
        Assert.Equal(KanbanColumn.InProgress, restored.Column);
        Assert.Equal(card.TaskId, restored.TaskId);
        Assert.Equal(card.RunId, restored.RunId);
        second.Board.EnableDispatch();
        Assert.Empty(second.Board.DispatchDue(cancellationToken: second.Token));
        Assert.Empty(second.Requests);
        owner.Continue.TrySetResult();
        var review = await second.Finished(card.Id);
        Assert.Equal(KanbanColumn.Review, review.Column);
        Assert.Equal("reply to hold", review.Summary);
        Assert.Single(owner.Requests);
    }

    [Fact]
    public async Task ReservationWithoutAnInboxRecordIsHeldForExplicitReview()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var card = app.Board.Create("Pending", assignee: "main");
        var journal = JsonNode.Parse(app.Store.Setting(Key)!)!;
        var entry = journal[0]!;
        var chatId = Guid.NewGuid().ToString("N");
        entry["Column"] = "InProgress";
        entry["Attempts"] = new JsonArray(new JsonObject
        {
            ["AgentId"] = "main",
            ["ChatId"] = chatId,
            ["SessionId"] = $"pawapp:agent-kanban:{card.Id}:{chatId}",
            ["StartedAt"] = DateTimeOffset.UtcNow
        });
        app.Store.SetSetting(Key, journal.ToJsonString());
        app.Board.EnableDispatch();
        Assert.Empty(app.Board.DispatchDue(cancellationToken: app.Token));
        var interrupted = app.Board.Get(card.Id);
        Assert.Equal(KanbanColumn.Todo, interrupted.Column);
        Assert.Equal(TaskState.Failed, interrupted.LastAttempt?.State);
        Assert.Contains("interrupted", interrupted.Error);
        Assert.Empty(app.Requests);
    }

    [Fact]
    public async Task UnrelatedChatCannotBeReadOrDeletedByForgingAStoredAttempt()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var card = app.Board.Run(app.Board.Create("Result", assignee: "main").Id);
        await app.Finished(card.Id);
        var other = ChatSpec.Create("main", "Important");
        app.Store.SaveChat(other);
        app.Store.Append(other.Id, new ChatMessage(Role.User, "Private message"));
        var journal = JsonNode.Parse(app.Store.Setting(Key)!)!;
        journal[0]!["Attempts"]![0]!["ChatId"] = other.Id;
        app.Store.SetSetting(Key, journal.ToJsonString());
        Assert.Empty(app.Board.Result(card.Id));
        app.Board.Delete(card.Id);
        Assert.NotNull(app.Store.GetChat(other.Id));
        Assert.Equal("Private message", Assert.Single(app.Store.History(other.Id)).Text);
    }

    [Fact]
    public async Task CompletedRunReconcilesAfterHostRestartBeforeBoardWasRead()
    {
        using var profile = new Profile();
        string id;
        await using (var app = profile.Open())
        {
            var card = app.Board.Run(app.Board.Create("Report", assignee: "main").Id);
            id = card.Id;
            var wait = await app.Inbox.WaitAsync("main", card.LastAttempt!.SessionId, [card.TaskId!],
                timeoutSeconds: 10, cancellationToken: app.Token);
            Assert.False(wait.TimedOut);
            Assert.Equal(TaskState.Completed, Assert.Single(wait.Tasks).State);
        }

        await using var reopened = profile.Open();
        var review = reopened.Board.Get(id);
        Assert.Equal(KanbanColumn.Review, review.Column);
        Assert.Equal("reply to Report", Assert.Single(reopened.Board.Result(id)).Text);
        Assert.Equal(review.Revision, reopened.Board.Get(id).Revision);
        Assert.Empty(reopened.Requests);
    }
}
