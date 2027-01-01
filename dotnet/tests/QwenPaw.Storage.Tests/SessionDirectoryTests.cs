using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class SessionDirectoryTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-session-list-");
    private readonly PawStore _store;

    public SessionDirectoryTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "http://localhost:9000/v1", "test"));
        _store.SaveAgent(new("one", "One", "", "p"));
        _store.SaveAgent(new("two", "Two", "", "p"));
    }

    private ChatSpec Chat(string id, string name = "Title", string user = "local", string channel = "console",
        bool archived = false, string owner = "one", int created = 0, int updated = 0, bool pinned = false)
    {
        var chat = new ChatSpec(id, "storage-" + id, owner, name, "session-" + id, user, channel,
            Epoch.AddSeconds(created), Epoch.AddSeconds(updated), Pinned: pinned, Archived: archived);
        _store.SaveChat(chat);
        return chat;
    }

    private SessionPage List(SessionQuery query) => _store.ListSessions(query, Token);
    private SessionSnapshot Snapshot(ChatSpec chat) => _store.GetSession(chat.AgentId, chat.Id, Token)!;

    [Fact]
    public void SeparateTabsApplyAllThreeLiteralFiltersWithinTheChosenAgent()
    {
        var wanted = Chat("match", "100% ПРИВЕТ_🌊", "ÄLİCE", "chat");
        Chat("incorrect-name", "1000 ПРИВЕТ_🌊", "ÄLİCE", "chat");
        Chat("incorrect-user", "100% ПРИВЕТ_🌊", "Masha", "chat");
        Chat("other-channel", "100% ПРИВЕТ_🌊", "ÄLİCE", "Chat");
        Chat("archived", "100% ПРИВЕТ_🌊", "ÄLİCE", "chat", archived: true);
        Chat("archive-only", channel: "mobile", archived: true);
        Chat("other-owner", "100% ПРИВЕТ_🌊", "ÄLİCE", "chat", owner: "two");
        Chat("private", channel: "private", owner: "two");
        _store.Append("incorrect-name", new(Role.User, "100% ПРИВЕТ_🌊"));

        var query = new SessionQuery("one", Name: "% привет_🌊", UserId: "äl", Channel: "chat");
        var page = List(query);
        Assert.Equal(4, page.ActiveCount);
        Assert.Equal(2, page.ArchivedCount);
        Assert.Equal(1, page.Total);
        Assert.Equal(["Chat", "chat", "mobile"], page.Channels);
        Assert.False(page.ChannelsTruncated);
        Assert.Equal(wanted, Assert.Single(page.Rows).Chat);
        Assert.Equal("archived", Assert.Single(List(query with { Archived = true }).Rows).Chat.Id);
        Assert.Equal(2, List(query with { Channel = null }).Total);
        Assert.Empty(List(query with { Channel = "CHAT" }).Rows);
        Assert.Null(_store.GetSession("two", "match", Token));
        Assert.Null(_store.GetSession("one", "missing", Token));
        var empty = List(new("absent"));
        Assert.Empty(empty.Rows);
        Assert.Empty(empty.Channels);
        Assert.Equal(0, empty.ActiveCount + empty.ArchivedCount + empty.Total);
    }

    [Fact]
    public async Task TiesUseStableIdentityEvenAcrossPinnedRowsAndPageBoundaries()
    {
        Chat("c", created: 3, updated: 4, pinned: true);
        Chat("b", created: 2, updated: 4);
        Chat("a", created: 1, updated: 4);
        Chat("d", created: 0, updated: 5);
        var query = new SessionQuery("one", Limit: 2);
        var first = await _store.ListSessionsAsync(query, Token);
        var second = List(query with { Offset = 2 });
        Assert.Equal(4, first.Total);
        Assert.Equal(["d", "a"], first.Rows.Select(row => row.Chat.Id));
        Assert.Equal(["b", "c"], second.Rows.Select(row => row.Chat.Id));
        Assert.Empty(List(query with { Offset = 4 }).Rows);
        Assert.Equal(["a", "b"], List(query with { Descending = false }).Rows.Select(row => row.Chat.Id));
        Assert.Equal(["c", "b"], List(query with { Sort = SessionSort.Created }).Rows.Select(row => row.Chat.Id));
        Assert.Equal(["d", "a"], List(query with { Sort = SessionSort.Created, Descending = false })
            .Rows.Select(row => row.Chat.Id));
    }

    [Fact]
    public void BothPageAndChannelInventoryAreBounded()
    {
        for (int i = 0; i < 502; ++i) Chat($"c-{i:000}", channel: $"channel-{i:000}");
        var result = List(new("one", Limit: 100));
        Assert.Equal(502, result.Total);
        Assert.Equal(100, result.Rows.Count);
        Assert.Equal(500, result.Channels.Count);
        Assert.True(result.ChannelsTruncated);
        var last = List(new("one", Channel: "channel-501"));
        Assert.Equal("c-501", Assert.Single(last.Rows).Chat.Id);
    }

    [Fact]
    public void InvalidRequestsCannotExpandTheQuery()
    {
        Assert.Throws<ArgumentException>(() => List(new(" ")));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Limit: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Limit: 101)));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Offset: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Sort: (SessionSort)123)));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", UserId: new string('a', 257))));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Name: new string('a', 257))));
        Assert.Throws<ArgumentOutOfRangeException>(() => List(new("one", Channel: new string('a', 257))));
        Assert.Throws<ArgumentException>(() => _store.GetSession("one", "", Token));
    }

    [Fact]
    public async Task PreCancelledReadsLeaveTheWriterAvailable()
    {
        var chat = Chat("abc");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.GetSessionAsync("one", chat.Id, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ListSessionsAsync(new("one"), stop.Token));
        _store.Append(chat.Id, new(Role.User, "after cancellation"));
        Assert.Equal(1, Snapshot(chat).MessageCount);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }
}
