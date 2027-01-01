using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class MessageSearchTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-message-test-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main", "First topic");

    public MessageSearchTests()
    {
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "http://localhost:9000/v1", "test"));
        _store.SaveAgent(new("main", "Paw", "Help", "p"));
        _store.SaveAgent(new("other", "Other", "Help", "p"));
        _store.SaveChat(_chat);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private ChatSpec Create(string agent = "main", bool archived = false)
    {
        var chat = ChatSpec.Create(agent) with { Archived = archived };
        _store.SaveChat(chat);
        return chat;
    }

    private ChatMessage Append(string text, ChatSpec? chat = null, Role role = Role.User)
    {
        var message = new ChatMessage(role, text);
        _store.Append((chat ?? _chat).Id, message);
        return message;
    }

    [Fact]
    public async Task SearchReturnsScopedIndividualMessagesAndUsesExactArchiveState()
    {
        var second = Create();
        var archived = Create(archived: true);
        var other = Create("other");
        var first = Append("Here is a word");
        var later = Append("word word", second, Role.Assistant);
        var hidden = Append("word archived", archived);
        Append("word foreign", other);
        Append("word foreign archive", Create("other", true));

        var all = await _store.SearchMessagesAsync("main", "  WORD ", cancellationToken: Token);
        var saved = await _store.SearchMessagesAsync("main", "word", archived: true, cancellationToken: Token);
        var limited = await _store.SearchMessagesAsync("main", "word", chatId: _chat.Id, cancellationToken: Token);

        Assert.Equal([later.Id, first.Id], all.Hits.Select(h => h.MessageId));
        Assert.Equal([second.Id, _chat.Id], all.Hits.Select(h => h.Chat.Id));
        Assert.Equal(Role.Assistant, all.Hits[0].Role);
        Assert.Equal(later.CreatedAt, all.Hits[0].CreatedAt);
        Assert.Equal(_store.Rows(second.Id).Single().Seq, all.Hits[0].Seq);
        Assert.Equal(hidden.Id, Assert.Single(saved.Hits).MessageId);
        Assert.Equal(first.Id, Assert.Single(limited.Hits).MessageId);
        Assert.Null(all.NextBefore);
        foreach (var chat in new[] { other, archived })
        {
            var denied = await _store.SearchMessagesAsync("main", "word", chatId: chat.Id, cancellationToken: Token);
            Assert.Empty(denied.Hits);
            Assert.Null(denied.NextBefore);
        }
    }

    [Fact]
    public async Task ProjectionGetsNoHiddenDataAndOnlyRunsInsideSelectedScope()
    {
        var assistant = new ChatMessage(Role.Assistant, "⟦private headline⟧\npublic caption",
            ToolCalls: [new("call", "private argument", "private tool")],
            Attachments: [new("private file", "image/png", "cHJpdmF0ZQ==")],
            IsPartial: true, Reasoning: "private reasoning")
        { ContextTag = "marker" };
        _store.Append(_chat.Id, assistant);
        Append("private other", Create("other"));
        Append("private archived", Create(archived: true));
        Append("private unrelated", Create());
        int projected = 0;
        string Visible(ChatMessage message)
        {
            projected++;
            Assert.Equal(assistant.Id, message.Id);
            Assert.Equal(assistant.CreatedAt, message.CreatedAt);
            Assert.Equal(assistant.Role, message.Role);
            Assert.Equal(assistant.Text, message.Text);
            Assert.Equal(assistant.ContextTag, message.ContextTag);
            Assert.True(message.IsPartial);
            Assert.Null(message.Attachments);
            Assert.Null(message.Reasoning);
            Assert.Null(message.ToolCalls);
            return message.Text.Split('\n')[1];
        }

        var hidden = await _store.SearchMessagesAsync("main", "private", chatId: _chat.Id,
            cancellationToken: Token, visibleText: Visible);
        var visible = await _store.SearchMessagesAsync("main", "caption", chatId: _chat.Id,
            cancellationToken: Token, visibleText: Visible);

        Assert.Equal(2, projected);
        Assert.Empty(hidden.Hits);
        var hit = Assert.Single(visible.Hits);
        Assert.Equal("public caption", hit.Snippet);
        Assert.Equal("caption", hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
    }

    [Theory]
    [InlineData("First topic")]
    [InlineData("private")]
    [InlineData(" ")]
    [InlineData("")]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("' OR 1 = 1; --")]
    public async Task SearchIsLiteralAndNeverMatchesTitlesReasoningOrAttachments(string query)
    {
        _store.Append(_chat.Id, new ChatMessage(Role.Assistant, "only displayed text",
            Attachments: [new("private image", "image/png", "cHJpdmF0ZQ==")],
            ToolCalls: [new("id", "private call", "private arguments")], Reasoning: "private analysis"));
        var result = await _store.SearchMessagesAsync("main", query, cancellationToken: Token);
        Assert.Empty(result.Hits);
        Assert.Null(result.NextBefore);
    }

    [Fact]
    public async Task CursorSurvivesNewWritesDeletionOfPreviousPageAndRestart()
    {
        var second = Create();
        var oldest = Append("find one");
        Append("no match", second);
        var middle = Append("find two", second);
        var newest = Append("find three", second);
        var page = await _store.SearchMessagesAsync("main", "find", limit: 1, cancellationToken: Token);
        Assert.Equal(newest.Id, Assert.Single(page.Hits).MessageId);
        Assert.Equal(page.Hits[0].Seq, page.NextBefore);
        Append("find even newer");
        using var reopened = new PawStore(_root.FullName);
        var next = await reopened.SearchMessagesAsync("main", "find", limit: 1, before: page.NextBefore!.Value,
            cancellationToken: Token);
        Assert.Equal(middle.Id, Assert.Single(next.Hits).MessageId);
        reopened.DeleteChat(second.Id);
        var last = await reopened.SearchMessagesAsync("main", "find", limit: 1, before: next.NextBefore!.Value,
            cancellationToken: Token);
        Assert.Equal(oldest.Id, Assert.Single(last.Hits).MessageId);
        Assert.Null(last.NextBefore);
    }

    [Fact]
    public async Task EmptyBoundedPageKeepsAContinuationToAnOlderMatch()
    {
        var old = new ChatMessage(Role.User, "needle");
        _store.ReplaceHistory(_chat.Id, [old, .. Enumerable.Range(1, 2048).Select(i => new ChatMessage(Role.User, i.ToString()))]);

        var first = await _store.SearchMessagesAsync("main", "needle", cancellationToken: Token);
        Assert.Empty(first.Hits);
        Assert.NotNull(first.NextBefore);
        var second = await _store.SearchMessagesAsync("main", "needle", before: first.NextBefore.Value, cancellationToken: Token);

        Assert.Equal(old.Id, Assert.Single(second.Hits).MessageId);
        Assert.Null(second.NextBefore);
    }

    [Fact]
    public async Task PartialCommitRetainsItsStableSequenceAndDoesNotAppearTwice()
    {
        Append("older match");
        var draft = new ChatMessage(Role.Assistant, "draft match", IsPartial: true);
        _store.Append(_chat.Id, draft);
        var first = await _store.SearchMessagesAsync("main", "match", limit: 1, cancellationToken: Token);
        var original = Assert.Single(first.Hits);
        _store.Append(_chat.Id, draft with { Text = "final match", IsPartial = false });

        var next = await _store.SearchMessagesAsync("main", "match", before: first.NextBefore!.Value, cancellationToken: Token);
        Assert.Equal("older match", Assert.Single(next.Hits).Snippet);
        var updated = Assert.Single((await _store.SearchMessagesAsync("main", "final", cancellationToken: Token)).Hits);
        Assert.Equal(original.Seq, updated.Seq);
        Assert.Equal(original.MessageId, updated.MessageId);
        Assert.Equal("final match", updated.Snippet);
    }
}
