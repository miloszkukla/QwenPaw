using System.Runtime.CompilerServices;
using System.Text;
using QwenPaw.Core;
using QwenPaw.Documents;
using QwenPaw.Kanban;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Workspace;

namespace QwenPaw.Host.Tests;

public sealed class ApplicationTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-applications-");
    private readonly TestLoop _loop = new();
    private readonly PawHost _host;
    private readonly ChatSpec _chat;

    public ApplicationTests()
    {
        _host = new(_root.FullName, _loop);
        _chat = _host.CreateChat("default", providerId: "codex");
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("pptx")]
    [InlineData("xlsx")]
    [InlineData("pdf")]
    public async Task AttachmentsUseTheExtractedPreviewAcrossModelAdapters(string extension)
    {
        var name = "report." + extension;
        var draft = extension == "xlsx" ? new DocumentDraft("Report", Sheets: [new("Counts", [["Citrus", "1959"]])]) :
            new DocumentDraft("Report", "Citrus 1959");
        var bytes = await DocumentService.BuildAsync(name, draft, Token);
        using var stream = new MemoryStream(bytes);
        var attachment = await PawHost.AttachmentAsync(name, stream, Token);
        Assert.Equal(name, attachment.Name);
        Assert.Equal("text/plain", attachment.MediaType);
        Assert.Contains("1959", Encoding.UTF8.GetString(Convert.FromBase64String(attachment.DataBase64)));
        if (extension == "pdf")
        {
            stream.Position = 0;
            var raw = await PawHost.AttachmentAsync(name, stream, Token, nativePdf: true);
            Assert.Equal("application/pdf", raw.MediaType);
            Assert.Equal(bytes, Convert.FromBase64String(raw.DataBase64));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DocumentToolsAreExplicitAndNeedExactApproval(bool approve)
    {
        await ChatAsync(_chat);
        Assert.DoesNotContain(_loop.Request.Tools, tool => tool.Name.EndsWith("_document"));
        _host.EnableDocumentTools("default", true);
        _loop.Call = new("create-id", "create_document", """{"file_path":"report.docx","title":"Report","text":"citrus 1959"}""");
        await ApprovedAsync(approve);
        Assert.True(_loop.Request.Tools.Single(t => t.Name == _loop.Call.Name).RequiresApproval);
        Assert.Equal(approve, !_loop.Result!.IsError);
        Assert.Equal(approve, File.Exists(Path.Combine(_host.Workspace("default").Root, "report.docx")));
        if (approve) Assert.Contains("1959", (await _host.Documents("default").ReadAsync("report.docx", Token)).Text);
    }

    [Fact]
    public async Task HistorySqlRequiresExplicitApprovalInThisAgentsFullToolMode()
    {
        await _host.Runtime.Start(_chat.Id, "Initial message").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Request.Tools, tool => tool.Name == "recall_history_sql");
        new ScrollOptions(EnableHistoryQueries: true).Save(_host.Store, "default");
        await _host.Runtime.Start(_chat.Id, "Recall only", options: RunOptions.ScrollOnly()).Completion.WaitAsync(Token);
        Assert.Equal("recall_history", Assert.Single(_loop.Request.Tools).Name);
        _loop.Call = new("count", "recall_history_sql", """{"sql":"SELECT COUNT(*) AS n FROM history WHERE role='user'"}""");
        var outcome = await _host.Runtime.Start(_chat.Id, "Count previous questions").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, outcome.State);
        Assert.Contains(_loop.Request.Tools, tool => tool.Name == _loop.Call.Name);
        Assert.Contains("\"rows\":[[2]]", _loop.Result!.Text);
        _loop.Call = null;
        await _host.Runtime.Start(_chat.Id, "Background", options: new(Interactive: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Request.Tools, tool => tool.Name == "recall_history_sql");
        new ScrollOptions(Enabled: false, EnableHistoryQueries: true).Save(_host.Store, "default");
        await _host.Runtime.Start(_chat.Id, "Disabled").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Request.Tools, tool => tool.Name == "recall_history_sql");
    }

    [Fact]
    public async Task LinkedDatasetIsChatAndVersionScopedAndChangesRevokeBoundTools()
    {
        var path = Path.Combine(_root.FullName, "shipments.csv");
        await File.WriteAllTextAsync(path, "id,qty\nviolet,152\namber,138\n", Token);
        var data = _host.Data("default");
        var snapshot = await data.ImportCsvAsync("shipments", path, cancellationToken: Token);
        var other = _host.CreateChat("default");
        await _host.SelectDataAsync(_chat.Id, [snapshot.Id], Token);
        await ChatAsync(other);
        Assert.DoesNotContain(_loop.Request.Tools, t => t.Name.StartsWith("data_"));
        _loop.Call = new("query", "data_query", """{"dataset":"shipments","sql":"SELECT SUM(qty) AS total FROM records"}""");
        await ApprovedAsync(true);
        Assert.False(_loop.Result!.IsError, _loop.Result.Text);
        Assert.Contains("290", _loop.Result.Text);
        await ApprovedAsync(true, () => _host.SelectDataAsync(_chat.Id, [], Token));
        Assert.True(_loop.Result.IsError);
        Assert.Single(await data.HistoryAsync("shipments", Token));

        await _host.SelectDataAsync(_chat.Id, ["shipments"], Token);
        var grant = _host.SelectedData(_chat.Id);
        await data.RemoveAsync(snapshot.Id, Token);
        await data.ImportCsvAsync("shipments", path, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SelectDataAsync(_chat.Id, ["shipments"], Token, grant));
        _loop.Call = null;
        await ChatAsync(_chat);
        Assert.DoesNotContain(_loop.Request.Tools, t => t.Name.StartsWith("data_"));
        _host.Store.DeleteChat(_chat.Id);
        Assert.Empty(_host.SelectedData(_chat.Id));
    }

    [Fact]
    public async Task QueuedTasksRequireAHostOptInAndSuccessRequiresReview()
    {
        var card = _host.Board.Create("Verify total", "Two plus five", "default");
        Assert.Empty(_host.Board.DispatchDue(cancellationToken: Token));
        _host.SetBoardDispatch(true);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (_host.Board.Get(card.Id).Column == KanbanColumn.Todo) await Task.Delay(20, limit.Token);
        await foreach (var _ in _host.Board.WatchAsync(card.Id, limit.Token)) { }
        _host.SetBoardDispatch(false);
        var review = _host.Board.Get(card.Id);
        Assert.Equal(KanbanColumn.Review, review.Column);
        Assert.Single(review.Attempts);
        Assert.Equal("Complete.", Assert.Single(_host.Board.Result(card.Id)).Text);
        var done = _host.Board.Move(card.Id, KanbanColumn.Done, review.Revision);
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal(done.Revision, reopened.Board.Get(card.Id).Revision);
        Assert.False(reopened.Board.DispatchEnabled);
    }

    [Fact]
    public async Task PersonaSelectionReloadsAcrossHostsAndMemoryCanBeCompletelyExcluded()
    {
        var files = _host.Workspace("default");
        await files.WriteTextAsync("CUSTOM.md", "SAMPLE-11", Token);
        await files.WriteTextAsync("PROFILE.md", "SAMPLE-22", Token);
        await files.WriteMemoryAsync("SAMPLE-33", Token);
        await using var reopened = new PawHost(_root.FullName, _loop);
        _ = reopened.Memory("default");
        _host.SavePersona("default", new(["CUSTOM.md", "PROFILE.md"], Language: "ru"));
        var result = await reopened.Memory("default").BuildContextAsync("SAMPLE-33", Token);
        Assert.True(result.IndexOf("SAMPLE-11", StringComparison.Ordinal) >= 0);
        Assert.True(result.IndexOf("SAMPLE-22", StringComparison.Ordinal) > result.IndexOf("SAMPLE-11", StringComparison.Ordinal));
        Assert.DoesNotContain("SAMPLE-33", result);
        Assert.Equal("SAMPLE-22", await files.ReadTextAsync("PROFILE.md", Token));
        _host.SavePersona("default", new([], AutomaticMemory: true, Onboarding: true));
        result = await reopened.Memory("default").BuildContextAsync("", Token);
        Assert.Contains("SAMPLE-33", result);
        Assert.DoesNotContain("SAMPLE-11", result);
        Assert.Contains("BOOTSTRAP.md", result);
        _host.SavePersona("default", new([]));
        Assert.DoesNotContain("BOOTSTRAP.md", await reopened.Memory("default").BuildContextAsync("", Token));
        Assert.Throws<ArgumentException>(() => _host.SavePersona("default", new(["../private.md"])));
        _host.SaveSecurity("default", new(ProtectedPaths: ["CUSTOM.md"]));
        Assert.Throws<UnauthorizedAccessException>(() => _host.SavePersona("default", new(["CUSTOM.md"])));
    }

    private async Task ChatAsync(ChatSpec chat)
    {
        var run = _host.Runtime.Start(chat.Id, "Read inventory");
        var result = await run.Completion.WaitAsync(Token);
        Assert.True(result.State == RunState.Completed, result.Error);
    }

    private async Task ApprovedAsync(bool allow, Func<Task>? beforeDecision = null)
    {
        var run = _host.Runtime.Start(_chat.Id, "process report");
        int count = 0;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval) continue;
            count++;
            if (beforeDecision != null) await beforeDecision();
            Assert.True(_host.Tasks.Decide(approval, allow));
        }
        var result = await run.Completion;
        Assert.True(result.State == RunState.Completed, result.Error);
        Assert.Equal(1, count);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class TestLoop : IAgentLoop
    {
        public ToolCall? Call { get; set; }
        public ChatMessage? Result { get; private set; }
        public TurnRequest Request { get; private set; } = null!;

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Request = request;
            if (Call != null)
            {
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [Call]));
                Result = await execute(Call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: Result);
            }
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "Complete."));
        }
    }
}
