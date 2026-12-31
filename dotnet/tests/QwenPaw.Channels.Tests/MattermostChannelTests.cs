using System.Net.WebSockets;
using System.Text.Json;
using Xunit;

namespace QwenPaw.Channels.Tests;

public sealed class MattermostChannelTests
{
    private static readonly Uri Server = new("https://mm.invalid:8443/chat");
    private static readonly ChannelAccess Access = new(["human", "bot"], ["dm", "room", "other"]);
    private static readonly object Authenticated = new { seq_reply = 1, status = "OK" };

    private static object Posted(string id, string message = "hello", string kind = "O", string channel = "room",
        string sender = "human", string root = "") => new
    {
        @event = "posted",
        data = new
        {
            channel_type = kind,
            post = JsonSerializer.Serialize(new { id, channel_id = channel, user_id = sender, message, root_id = root })
        }
    };

    private static FakeHttp Identity(BotEnvironment env) => new(request =>
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://mm.invalid:8443/chat/api/v4/users/me", request.Url.AbsoluteUri);
        Assert.Equal($"Bearer {env.Bot}", request.Authorization);
        return new { id = "bot", username = "paw" };
    });

    private static MattermostChannel Create(BotEnvironment env, FakeSocket socket, bool follow = false) =>
        new(Access, Server, follow, env.BotVariable, Identity(env), (uri, _) =>
        {
            Assert.Equal("wss://mm.invalid:8443/chat/api/v4/websocket", uri.AbsoluteUri);
            return Task.FromResult<WebSocket>(socket);
        });

    [Fact]
    public async Task AuthenticatingFiltersPreChallengePostsAndRoutesOnlyAllowedMessages()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, new { seq_reply = 7, status = "OK" },
            Posted("early", "@paw early"), Authenticated,
            new { @event = "posted", data = new { channel_type = "D", post = "{" } },
            Posted("self", "@paw self", sender: "bot"), Posted("wrong", "@paw hi", sender: "Human"),
            Posted("wrong-room", "@paw hi", channel: "Room"), Posted("not-mentioned"),
            Posted("other-bot", "@paw2 help"), Posted("email", "name@paw.example"),
            Posted("empty", "@paw "), Posted("direct", "你好", "D", "dm"),
            Posted("threaded-dm", "ok", "D", "dm", root: "direct"),
            Posted("parent", "@PAW hello"), Posted("parent", "@PAW hello"),
            Posted("reply", "again @paw", "P", root: "parent"), Posted("no-tag", root: "parent"));

        using var channel = Create(env, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(socket.Disposed);
        var challenge = Assert.Single(socket.Sent);
        Assert.Equal(1, challenge.GetProperty("seq").GetInt32());
        Assert.Equal("authentication_challenge", challenge.GetProperty("action").GetString());
        Assert.Equal(env.Bot, challenge.GetProperty("data").GetProperty("token").GetString());
        Assert.Equal(
            [
                new("mattermost", "direct", "human", "mattermost_dm:dm", new("dm"), "你好", false),
                new("mattermost", "threaded-dm", "human", "mattermost_dm:dm", new("dm", "direct"), "ok", false),
                new("mattermost", "parent", "human", "mattermost_thread:parent", new("room", "parent"), "hello", true),
                new("mattermost", "reply", "human", "mattermost_thread:parent", new("room", "parent"), "again", true)
            ], receiver.Received);
    }

    [Fact]
    public async Task OnlyAcceptedThreadsInTheSameConversationCanBeFollowed()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var first = new FakeSocket(stop, Authenticated, Posted("root", "@paw test"));
        var second = new FakeSocket(stop, Authenticated, Posted("too-soon", root: "root"),
            Posted("root", "@paw test"), Posted("wrong-channel", channel: "other", root: "root"),
            Posted("wrong-sender", sender: "other", root: "root"), Posted("next", root: "root"));
        using var channel = new MattermostChannel(Access, Server, true, env.BotVariable, Identity(env),
            (_, _) => Task.FromResult<WebSocket>(first.Disposed ? second : first));
        var failing = new Receiver((_, _) => throw new IOException("Host unavailable"));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(failing, stop.Token));
        Assert.True(first.Disposed);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["root", "next"], receiver.Received.Select(m => m.EventId));
        Assert.All(receiver.Received, m => Assert.Equal(new ChannelTarget("room", "root"), m.Target));
    }

    [Fact]
    public async Task RejectedWebSocketChallengeClosesWithoutHandlingMessages()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, new { seq_reply = 1, status = "FAIL", error = env.Bot },
            Posted("ignored", "@paw test"));
        using var channel = Create(env, socket);
        var receiver = new Receiver();
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.DoesNotContain(env.Bot, error.Message);
        Assert.True(socket.Disposed);
        Assert.Empty(receiver.Received);
    }

    [Fact]
    public async Task InvalidRestIdentityDoesNotOpenASocket()
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => new { username = "paw" });
        using var channel = new MattermostChannel(Access, Server, false, env.BotVariable, http,
            (_, _) => throw new InvalidOperationException("Unexpected socket connection"));
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task OutboundPreservesReplyRootsTextAndChunkReceipts()
    {
        using var env = new BotEnvironment();
        int received = 0;
        var http = new FakeHttp(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://mm.invalid:8443/chat/api/v4/posts", request.Url.AbsoluteUri);
            Assert.Equal($"Bearer {env.Bot}", request.Authorization);
            return new { id = $"post-{++received}" };
        });
        using var channel = new MattermostChannel(Access, Server, false, env.BotVariable, http,
            (_, _) => throw new InvalidOperationException("Unexpected socket connection"));
        var reply = new string('a', 3999) + "🙌 done";
        Assert.Equal(["post-1", "post-2"], await channel.SendAsync(new("room", "root"), reply));
        Assert.All(http.Requests, request =>
        {
            Assert.Equal("room", request.Body.GetProperty("channel_id").GetString());
            Assert.Equal("root", request.Body.GetProperty("root_id").GetString());
            Assert.InRange(request.Body.GetProperty("message").GetString()!.Length, 1, 4000);
        });
        Assert.Equal(reply, string.Concat(http.Requests.Select(r => r.Body.GetProperty("message").GetString())));
        await channel.SendAsync(new("dm"), "hello");
        Assert.Equal("", http.Requests.Last().Body.GetProperty("root_id").GetString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("Room"), "not allowed"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("room", "../bad"), "no"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            channel.SendAsync(new("room"), "stop", new CancellationToken(true)));
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task MissingTokenOrPostReceiptFailsClosed()
    {
        using var env = new BotEnvironment();
        Assert.Throws<InvalidOperationException>(() =>
            new MattermostChannel(Access, Server, botTokenVariable: Guid.NewGuid().ToString("N")));
        using var channel = new MattermostChannel(Access, Server, false, env.BotVariable,
            new FakeHttp(_ => new { id = "" }), (_, _) => throw new InvalidOperationException("Unexpected socket"));
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.SendAsync(new("room"), "hello"));
    }
}
