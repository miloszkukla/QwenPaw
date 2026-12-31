namespace QwenPaw.Channels.Tests;

public sealed class MatrixChannelTests
{
    private static readonly Uri Homeserver = new("https://hs.example.org/prefix");
    private const string Api = "/prefix/_matrix/client/v3/";
    private const string Bot = "@agent:example.org";
    private const string Sender = "@alice:example.org";
    private const string Room = "!room:example.org";
    private static readonly ChannelAccess Access = new([Sender, Bot], [Room]);
    private static readonly object Identity = new { user_id = Bot, device_id = "bot-device" };
    private static readonly object Created = new { type = "m.room.create", state_key = "" };

    private static MatrixChannel Open(BotEnvironment env, FakeHttp http, string? since = null) =>
        new(Access, Homeserver, Bot, true, env.BotVariable, since, http);

    private static object Members(bool group = false)
    {
        var joined = new Dictionary<string, object> { [Bot] = new { }, [Sender] = new { } };
        if (group)
            joined["@other:example.org"] = new { };
        return new { joined };
    }

    private static object Message(string id, string body, string sender = Sender, string type = "m.room.message",
        string? mention = null) => new
    {
        type,
        sender,
        event_id = id,
        content = new Dictionary<string, object>
        {
            ["msgtype"] = "m.text",
            ["body"] = body,
            ["m.mentions"] = new { user_ids = new[] { mention } }
        }
    };

    private static object Batch(string next, params object[] events) => new
    {
        next_batch = next,
        rooms = new
        {
            join = new Dictionary<string, object>
            {
                [Room] = new { timeline = new { events } },
                ["!Room:example.org"] = new { timeline = new { events = new[] { Message("$denied", "blocked") } } }
            }
        }
    };

    [Fact]
    public async Task InitialCatchUpIsSuppressedAndLiveSyncChecksExactSenderRoomAndBot()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        int polls = 0;
        var http = new FakeHttp(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer " + env.Bot, request.Authorization);
            Assert.DoesNotContain(env.Bot, request.Url.AbsoluteUri);
            string path = Uri.UnescapeDataString(request.Url.AbsolutePath);
            if (path == Api + "account/whoami")
                return Identity;
            if (path == Api + $"rooms/{Room}/joined_members")
                return Members();
            Assert.Equal(Api + "sync", path);
            if (++polls == 1)
            {
                Assert.Contains("full_state=true", request.Url.Query);
                Assert.DoesNotContain("since=", request.Url.Query);
                return Batch("old+/=", Message("$old", "historical"));
            }
            if (polls == 2)
            {
                Assert.Contains("since=old%2B%2F%3D", request.Url.Query);
                return Batch("new", Message("$own", "self", Bot), Message("$wrong", "blocked", "@Alice:example.org"),
                    Message("$ciphertext", "hidden", type: "m.room.encrypted"), Message("$no", "NO_REPLY"),
                    Message("$hello", "hello"), Message("$reset", "/reset"));
            }
            Assert.Contains("since=new", request.Url.Query);
            stop.Cancel();
            return Batch("end");
        });
        using var channel = Open(env, http);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(3, polls);
        Assert.Equal(2, receiver.Received.Count);
        Assert.Equal(new IncomingMessage("matrix", "$hello", Sender, "matrix:" + Room, new(Room), "hello", false),
            receiver.Received[0]);
        Assert.Equal("/clear", receiver.Received[1].Text);
        Assert.Single(http.Requests, r => r.Url.AbsolutePath.EndsWith("/joined_members"));
    }

    [Fact]
    public async Task SavedCursorReplaysAfterHostRejectionAndGroupsRequireMentions()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var http = new FakeHttp(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("whoami"))
                return Identity;
            if (request.Url.AbsolutePath.EndsWith("joined_members"))
                return Members(group: true);
            if (request.Url.Query.Contains("since=done"))
            {
                stop.Cancel();
                return Batch("end");
            }
            Assert.Contains("since=saved", request.Url.Query);
            Assert.Contains("full_state=true", request.Url.Query);
            return Batch("done", Message("$none", "hello"), Message("$other", "hello", mention: Sender),
                Message("$prefix", Bot + "x: spoof"), Message("$direct", Bot + ": hello"),
                Message("$mention", "question", mention: Bot));
        });
        using var channel = Open(env, http, "saved");
        var rejected = new Receiver((_, _) => throw new IOException("Host unavailable."));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(rejected, stop.Token));
        Assert.Equal("saved", channel.NextBatch);
        Assert.Equal("$direct", Assert.Single(rejected.Received).EventId);

        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["$direct", "$mention"], receiver.Received.Select(m => m.EventId));
        Assert.All(receiver.Received, m => Assert.True(m.IsGroup));
        Assert.Equal("hello", receiver.Received[0].Text);
    }

    [Fact]
    public async Task RoomSendUsesAuthenticatedPutUniqueTransactionsAndOrderedReceipts()
    {
        using var env = new BotEnvironment();
        int sent = 0;
        var http = new FakeHttp(request =>
        {
            Assert.Equal("Bearer " + env.Bot, request.Authorization);
            var path = Uri.UnescapeDataString(request.Url.AbsolutePath);
            if (path == Api + "account/whoami")
                return Identity;
            if (path == Api + $"rooms/{Room}/state")
                return new[] { Created };
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.StartsWith(Api + $"rooms/{Room}/send/m.room.message/", path);
            Assert.Equal("m.text", request.Body.GetProperty("msgtype").GetString());
            return new { event_id = "$" + ++sent };
        });
        using var channel = Open(env, http);
        string text = new string('x', 7999) + "🙂hello";
        Assert.Equal(["$1", "$2"], await channel.SendAsync(new(Room), text));
        var puts = http.Requests.Where(r => r.Method == HttpMethod.Put).ToArray();
        Assert.NotEqual(puts[0].Url, puts[1].Url);
        Assert.Equal(text, string.Concat(puts.Select(r => r.Body.GetProperty("body").GetString())));
    }

    [Fact]
    public async Task RechecksEncryptionBeforeEveryChunk()
    {
        using var env = new BotEnvironment();
        int checks = 0;
        var http = new FakeHttp(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("whoami"))
                return Identity;
            if (request.Url.AbsolutePath.EndsWith("state"))
                return ++checks == 1 ? new[] { Created } : new[] { Created, new { type = "m.room.encryption" } };
            return new { event_id = "$first" };
        });
        using var channel = Open(env, http);
        await Assert.ThrowsAsync<NotSupportedException>(() => channel.SendAsync(new(Room), new string('a', 8001)));
        Assert.Single(http.Requests, r => r.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncryptedOrIncompleteRoomStatePreventsPlaintextDelivery(bool encrypted)
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("whoami"))
                return Identity;
            return encrypted ? new[] { Created, new { type = "m.room.encryption" } } : Array.Empty<object>();
        });
        using var channel = Open(env, http);
        if (encrypted)
            await Assert.ThrowsAsync<NotSupportedException>(() => channel.SendAsync(new(Room), "secret"));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => channel.SendAsync(new(Room), "secret"));
        Assert.DoesNotContain(http.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task IdentityMismatchBlocksBothSyncAndSend()
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => new { user_id = Sender });
        using var channel = Open(env, http);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.RunAsync(new Receiver(), default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new(Room), "blocked"));
        Assert.All(http.Requests, r => Assert.Equal(Api + "account/whoami", r.Url.AbsolutePath));
    }

    [Fact]
    public async Task DeniedDestinationsSuppressedResponsesAndCancellationDoNotSend()
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => throw new InvalidOperationException());
        using var channel = Open(env, http);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("!Room:example.org"), "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new(Room, "$thread"), "x"));
        Assert.Empty(await channel.SendAsync(new(Room), "NO_REPLY"));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.SendAsync(new(Room), "x", stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(new Receiver(), stop.Token));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void MissingTokenAndInsecureRemoteEndpointAreRejected()
    {
        using var env = new BotEnvironment();
        Assert.Throws<InvalidOperationException>(() => new MatrixChannel(Access, Homeserver, Bot,
            accessTokenVariable: "MATRIX_MISSING_" + Guid.NewGuid().ToString("N")));
        Assert.Throws<ArgumentException>(() => new MatrixChannel(Access, new Uri("http://hs.example.org/"), Bot,
            accessTokenVariable: env.BotVariable));
    }
}
