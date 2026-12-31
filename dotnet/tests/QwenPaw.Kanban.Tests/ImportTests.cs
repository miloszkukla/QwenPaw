using Xunit;

namespace QwenPaw.Kanban.Tests;

public class ImportTests
{
    [Fact]
    public async Task UpstreamPreviewDoesNotImportRunAuthorityOrChangeExistingWork()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        var board = app.Board;
        board.EnableDispatch();
        const string data = """
            [
              {"id":"11111111-1111-1111-1111-111111111111","title":"任务","description":"Summary",
               "status":"in_progress","assignee":"main","created_at":1700000000.125,
               "task_id":"untrusted","run_id":"untrusted","attempts":[{"approval":true}]},
              {"id":"22222222-2222-2222-2222-222222222222","title":"Queued",
               "status":"todo","assignee":"other","language":"en"},
              {"id":"33333333-3333-3333-3333-333333333333","title":"Approved","status":"done"},
              {"id":"44444444-4444-4444-4444-444444444444","title":"Reviewed","status":"review"},
              {"id":"55555555-5555-5555-5555-555555555555","title":"Unassigned","status":"backlog"}
            ]
            """;
        var preview = board.PreviewUpstream(data);
        Assert.Empty(board.List());
        Assert.Equal(5, preview.Cards.Count);
        var first = preview.Cards[0];
        Assert.Equal("任务", first.Title);
        Assert.Equal("zh", first.Language);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000000125), first.CreatedAt);
        Assert.Equal(KanbanColumn.Todo, first.Column);
        Assert.NotNull(first.Error);
        Assert.Equal(5, board.Import(preview));
        Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
        Assert.Empty(app.Requests);
        Assert.All(board.List(), c => Assert.Empty(c.Attempts));
        Assert.Equal(2, board.Columns()[KanbanColumn.Todo].Count);
        Assert.Single(board.Columns()[KanbanColumn.Review]);
        Assert.Single(board.Columns()[KanbanColumn.Done]);
        Assert.Single(board.Columns()[KanbanColumn.Backlog]);
        board.Edit(first.Id, "Local change", "");
        Assert.Equal(0, board.Import(preview));
        Assert.Equal("Local change", board.Get(first.Id).Title);
        Assert.Empty(board.DispatchDue(cancellationToken: app.Token));
        board.Move(first.Id, KanbanColumn.Todo);
        var selected = Assert.Single(board.DispatchDue(cancellationToken: app.Token));
        Assert.Equal(first.Id, selected.Id);
        Assert.NotEqual("untrusted", selected.TaskId);
        await app.Finished(first.Id);
        Assert.Single(app.Requests);
    }

    [Fact]
    public async Task InvalidIssueArraysFailAsAUnit()
    {
        using var profile = new Profile();
        await using var app = profile.Open();
        const string row = """{"id":"11111111-1111-1111-1111-111111111111","title":"Task"}""";
        foreach (var json in new[]
        {
            "{}", "[null]", "[{}]", $"[{row},{row}]", $"[{row},{{}}]",
            """[{"id":"11111111-1111-1111-1111-111111111111","title":"x","title":"other"}]""",
            """[{"id":"11111111-1111-1111-1111-111111111111","created_at":"invalid"}]""",
            """[{"id":"11111111-1111-1111-1111-111111111111","status":"forged"}]"""
        })
            Assert.Throws<InvalidDataException>(() => app.Board.PreviewUpstream(json));
        Assert.Empty(app.Board.List());
    }
}
