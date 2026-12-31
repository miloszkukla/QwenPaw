using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels.Tests;

public sealed class QQChannelTests
{
    private static readonly ChannelAccess Access = new(["actor-A"],
        ["qq:c2c:actor-A", "qq:group:group-A", "qq:guild:channel-A", "qq:dm:guild-A"]);
    private static readonly object Hello = new { op = 10, d = new { heartbeat_interval = 45000 } };
    private static readonly object Ready = new { op = 0, t = "READY", s = 1, d = new { session_id = "session-A" } };
    private static readonly object Reconnect = new { op = 7 };
    private const string Gateway = "wss://api.bot.qq.com/websocket/";

    private static object Event(string type, int sequence = 2, string sender = "actor-A", string group = "group-A",
        string? text = " hello ", string? id = null, bool mentioned = false, bool bot = false) => new
    {
        op = 0, t = type, s = sequence,
        d = new
        {
            id = id ?? $"message-{sequence}", content = text,
            author = new { user_openid = sender, member_openid = sender, id = sender, bot },
            group_openid = group, channel_id = "channel-A", guild_id = "guild-A",
            mentions = new[] { new { is_you = mentioned, member_openid = "bot-A" } }
        }
    };

    private static FakeHttp Api(BotEnvironment env, Func<Request, object>? send = null, string url = Gateway)
    {
        int tokens = 0;
        return new FakeHttp(request =>
        {
            Assert.Equal("https", request.Url.Scheme);
            Assert.Equal("api.bot.qq.com", request.Url.Host);
            if (request.Url.AbsolutePath == "/app/getAppAccessToken")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Authorization);
                Assert.Equal(env.Bot, request.Body.Text("appId"));
                Assert.Equal(env.App, request.Body.Text("clientSecret"));
                return new { access_token = $"test-{env.Bot}-{++tokens}", expires_in = "7200" };
            }
            Assert.Equal($"QQBot test-{env.Bot}-{tokens}", request.Authorization);
            if (request.Url.AbsolutePath == "/gateway")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                return new { url };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            return send?.Invoke(request) ?? new { id = "sent" };
        });
    }

    private static QQChannel Create(BotEnvironment env, FakeHttp http, CancellationTokenSource stop,
        bool requireMention, params WebSocket[] sockets)
    {
        var pending = new Queue<WebSocket>(sockets);
        return new QQChannel(Access, requireMention, env.BotVariable, env.AppVariable, http, (url, _) =>
        {
            Assert.Equal(Gateway, url.AbsoluteUri);
            return Task.FromResult(pending.Dequeue());
        }, (_, token) =>
        {
            if (pending.Count == 0)
                stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("C2C_MESSAGE_CREATE", "qq:c2c:actor-A", "/v2/users/actor-A/messages", false, true)]
    [InlineData("GROUP_AT_MESSAGE_CREATE", "qq:group:group-A", "/v2/groups/group-A/messages", true, true)]
    [InlineData("GROUP_MESSAGE_CREATE", "qq:group:group-A", "/v2/groups/group-A/messages", true, true)]
    [InlineData("AT_MESSAGE_CREATE", "qq:guild:channel-A", "/channels/channel-A/messages", true, false)]
    [InlineData("DIRECT_MESSAGE_CREATE", "qq:dm:guild-A", "/dms/guild-A/messages", false, false)]
    public async Task GatewayAdmissionAndPassiveRepliesKeepTheNativeRoute(
        string type, string session, string path, bool group, bool sequenced)
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready, Event(type), Reconnect);
        var http = Api(env);
        using var channel = Create(env, http, stop, false, socket);
        var receiver = new Receiver(async (message, ct) =>
        {
            var ids = await channel.SendAsync(message.Target, "reply", ct);
            Assert.Equal("sent", Assert.Single(ids));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(socket.Disposed);
        var login = socket.Sent.First();
        Assert.Equal(2, login.Number("op"));
        Assert.Equal($"QQBot test-{env.Bot}-1", login.Field("d").Text("token"));
        Assert.Equal((1 << 30) | (1 << 12) | (1 << 25), login.Field("d").Number("intents"));
        Assert.Equal([0, 1], login.Field("d").Field("shard").EnumerateArray().Select(i => i.GetInt32()));
        Assert.Equal(new IncomingMessage("qq", "message:message-2", "actor-A", session,
            new(session, "message-2"), "hello", group), Assert.Single(receiver.Received));
        Assert.Equal(3, http.Requests.Count);
        var sent = http.Requests[2];
        Assert.Equal(path, sent.Url.AbsolutePath);
        Assert.Equal("reply", sent.Body.Text("content"));
        Assert.Equal("message-2", sent.Body.Text("msg_id"));
        Assert.Equal(sequenced ? 1L : null, sent.Body.Number("msg_seq"));
        Assert.Equal(sequenced ? 0L : null, sent.Body.Number("msg_type"));
    }

    [Fact]
    public async Task GroupMentionGateAndAllowlistsRejectUnauthorizedEventsAndIgnoreReplays()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready,
            Event("GROUP_AT_MESSAGE_CREATE", 2, sender: "Actor-A"),
            Event("GROUP_AT_MESSAGE_CREATE", 3, group: "group-B"),
            Event("GROUP_AT_MESSAGE_CREATE", 4, bot: true),
            Event("GROUP_MESSAGE_CREATE", 5, text: "<@bot-A> impostor"),
            Event("GROUP_MESSAGE_CREATE", 6, text: "<@bot-A> accepted", mentioned: true),
            Event("GROUP_AT_MESSAGE_CREATE", 6, text: "same sequence"),
            Event("GROUP_AT_MESSAGE_CREATE", 7, id: "message-6"),
            Event("GROUP_AT_MESSAGE_CREATE", 8, text: "native mention"),
            Event("C2C_MESSAGE_CREATE", 9, text: "direct"),
            Event("INTERACTION_CREATE", 10), Reconnect);
        using var channel = Create(env, Api(env), stop, true, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["accepted", "native mention", "direct"], receiver.Received.Select(m => m.Text));
    }

    [Theory]
    [InlineData(true, 6, 1)]
    [InlineData(false, 2, 2)]
    public async Task ResumeUsesTheLastHandedOffSequenceAndInvalidSessionsRefreshCredentials(
        bool resumable, int op, int tokenCount)
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var first = new FakeSocket(stop, Hello, Ready, Event("C2C_MESSAGE_CREATE"), new { op = 1 },
            new { op = 11 }, new { op = 9, d = resumable });
        var next = new FakeSocket(stop, Hello, resumable ? new { op = 0, t = "RESUMED", s = 3 } : Ready,
            Event("C2C_MESSAGE_CREATE", 4), Reconnect);
        var http = Api(env);
        using var channel = Create(env, http, stop, false, first, next);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Contains(first.Sent, frame => frame.Number("op") == 1);
        Assert.Equal(op, next.Sent[0].Number("op"));
        var login = next.Sent[0].Field("d");
        Assert.Equal($"QQBot test-{env.Bot}-{tokenCount}", login.Text("token"));
        Assert.Equal(tokenCount, http.Requests.Count(request => request.Url.AbsolutePath == "/app/getAppAccessToken"));
        if (resumable)
        {
            Assert.Equal("session-A", login.Text("session_id"));
            Assert.Equal(2, login.Number("seq"));
        }
        Assert.Equal(["message:message-2", "message:message-4"], receiver.Received.Select(m => m.EventId));
    }

    [Fact]
    public async Task PassiveRepliesRejectForgedCrossConversationAndCrossAccountSourcesBeforeTransport()
    {
        using var env = new BotEnvironment();
        using var other = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready, Event("GROUP_MESSAGE_CREATE"), Reconnect);
        var http = Api(env);
        var otherHttp = Api(other);
        using var channel = Create(env, http, stop, false, socket);
        using var second = Create(other, otherHttp, stop, false);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        var target = Assert.Single(receiver.Received).Target;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            channel.SendAsync(target with { ConversationId = "qq:c2c:actor-A" }, "wrong conversation"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            channel.SendAsync(target with { ThreadId = "not-seen" }, "bogus"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("qq:group:group-B"), "no"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => second.SendAsync(target, "different account"));
        Assert.Equal(2, http.Requests.Count);
        Assert.Empty(otherHttp.Requests);
    }

    [Fact]
    public async Task PartialFailureReservesReplySequencesAndNeverReplaysTheRequest()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready, Event("C2C_MESSAGE_CREATE"), Reconnect);
        var sent = new List<long?>();
        var http = Api(env, request =>
        {
            sent.Add(request.Body.Number("msg_seq"));
            Assert.InRange(request.Body.Text("content")!.Length, 1, 3000);
            if (sent.Count == 2)
                throw new HttpRequestException("Uncertain delivery");
            return new { id = $"id-{sent.Count}" };
        });
        using var channel = Create(env, http, stop, false, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        var target = Assert.Single(receiver.Received).Target;
        await Assert.ThrowsAsync<HttpRequestException>(() => channel.SendAsync(target, new string('a', 3100)));
        Assert.Equal([1L, 2L], sent);
        Assert.Equal("id-3", Assert.Single(await channel.SendAsync(target, "another")));
        Assert.Equal([1L, 2L, 3L], sent);
    }

    [Fact]
    public async Task TokenAcquisitionIsIsolatedAndPrecancelledSendsPerformNoIo()
    {
        using var env = new BotEnvironment();
        using var other = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var primary = Api(env);
        var secondary = Api(other);
        using var first = Create(env, primary, stop, false);
        using var second = Create(other, secondary, stop, false);
        var target = new ChannelTarget("qq:guild:channel-A");
        await first.SendAsync(target, "first");
        await second.SendAsync(target, "second");
        await first.SendAsync(target, "third");
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.SendAsync(target, "cancel", stop.Token));
        Assert.Equal(3, primary.Requests.Count);
        Assert.Equal(2, secondary.Requests.Count);
        Assert.False(primary.Requests[1].Body.TryGetProperty("msg_id", out _));
    }

    [Fact]
    public async Task PlatformErrorOnSuccessfulHttpStatusDoesNotExposeSecretsOrReturnAReceipt()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var http = Api(env, _ => new { id = "fake", err_code = 11298, message = env.App });
        using var channel = Create(env, http, stop, false);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => channel.SendAsync(new("qq:dm:guild-A"), "x"));
        Assert.DoesNotContain(env.App, error.ToString());
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData("ws://api.bot.qq.com/websocket")]
    [InlineData("wss://api.bot.qq.com.example.org/websocket")]
    public async Task RejectsUntrustedGatewaysBeforeSendingASecret(string url)
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        using var channel = Create(env, Api(env, url: url), stop, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), stop.Token));
    }

    [Fact]
    public async Task FailedAdmissionIsRetriableWithoutLosingTheOriginalId()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var first = new FakeSocket(stop, Hello, Ready, Event("AT_MESSAGE_CREATE"), Reconnect);
        var repeat = new FakeSocket(stop, Hello, Ready, Event("AT_MESSAGE_CREATE"), Reconnect);
        using var channel = Create(env, Api(env), stop, false, first, repeat);
        var failed = new Receiver((_, _) => throw new IOException("Host queue unavailable"));
        var receiver = new Receiver();
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(failed, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(Assert.Single(failed.Received), Assert.Single(receiver.Received));
    }

    [Fact]
    public async Task IdleHeartbeatUsesLastAcceptedSequenceAndMissingAckCausesReconnect()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new FakeSocket(stop, Hello, Ready, Event("C2C_MESSAGE_CREATE"), Reconnect);
        var idle = new IdleGateway();
        var next = new FakeSocket(stop, Hello, new { op = 0, t = "RESUMED", s = 3 },
            Event("C2C_MESSAGE_CREATE", 4), Reconnect);
        using var channel = Create(env, Api(env), stop, false, first, idle, next);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(idle.Disposed);
        Assert.Equal(1, idle.Heartbeats);
        Assert.Equal(2, next.Sent[0].Field("d").Number("seq"));
        Assert.Equal(["message:message-2", "message:message-4"], receiver.Received.Select(m => m.EventId));
    }

    private sealed class IdleGateway : WebSocket
    {
        private bool _ready;
        public int Heartbeats { get; private set; }
        public bool Disposed { get; private set; }
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Dispose();
        public override void Dispose() => Disposed = true;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_ready)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            _ready = true;
            byte[] hello = JsonSerializer.SerializeToUtf8Bytes(new { op = 10, d = new { heartbeat_interval = 15 } });
            hello.AsSpan().CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(hello.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            var frame = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
            if (frame.Number("op") == 1)
            {
                Assert.Equal(2, frame.Number("d"));
                Heartbeats++;
            }
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
