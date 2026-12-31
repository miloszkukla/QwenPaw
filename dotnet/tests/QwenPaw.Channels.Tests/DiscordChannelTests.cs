using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels.Tests;

public sealed class DiscordChannelTests
{
    private static readonly ChannelAccess Access = new(["42", "99"], ["51", "52", "53"]);
    private static readonly object Hello = new { op = 10, d = new { heartbeat_interval = 45000 } };
    private static readonly object Ready = Dispatch(1, "READY", new
    {
        session_id = "session-a", user = new { id = "99" }, resume_gateway_url = "wss://gateway-us-east1-b.discord.gg"
    });
    private static readonly object Reconnect = new { op = 7 };

    private static object Dispatch(int sequence, string type, object data) => new { op = 0, s = sequence, t = type, d = data };

    private static object Message(int sequence, string sender = "42", string channel = "51", bool bot = false,
        string? guild = "7", string content = "hello", bool mention = false, bool everyone = false,
        string? role = null, int flags = 0, string? id = null) =>
        Dispatch(sequence, "MESSAGE_CREATE", new
        {
            id = id ?? sequence.ToString(), channel_id = channel, guild_id = guild, author = new { id = sender, bot },
            content, flags, mention_everyone = everyone,
            mentions = mention ? new[] { new { id = "99" } } : [],
            mention_roles = role == null ? Array.Empty<string>() : [role]
        });

    private static DiscordChannel Channel(BotEnvironment env, CancellationTokenSource stop,
        bool requireMention, bool acceptBotMessages, params WebSocket[] sockets)
    {
        var pending = new Queue<WebSocket>(sockets);
        var http = new FakeHttp(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://discord.com/api/v10/gateway/bot", request.Url.AbsoluteUri);
            Assert.Equal($"Bot {env.Bot}", request.Authorization);
            return new { url = "wss://gateway.discord.gg" };
        });
        return new DiscordChannel(Access, requireMention, acceptBotMessages, env.BotVariable, http, (url, _) =>
        {
            Assert.Equal("wss", url.Scheme);
            Assert.Equal("?v=10&encoding=json", url.Query);
            Assert.True(url.Host == "gateway.discord.gg" || url.Host == "gateway-us-east1-b.discord.gg");
            return Task.FromResult(pending.Dequeue());
        }, (_, token) =>
        {
            if (pending.Count == 0)
                stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task GatewayIdentifiesAndFiltersByExactSenderAndConversationIncludingThreadStarters()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready,
            Message(2, sender: "43"), Message(3, channel: "54"), Message(4, sender: "99"),
            Message(5, bot: true), Message(6, content: " "), Message(7, channel: "52", guild: null),
            Message(8, id: "53", flags: 32), Message(9, id: "54", flags: 32),
            Message(10, channel: "53"), Message(11, id: "10"), Reconnect);
        using var channel = Channel(env, stop, false, false, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(socket.Disposed);
        var auth = socket.Sent.First().GetProperty("d");
        Assert.Equal(2, socket.Sent.First().GetProperty("op").GetInt32());
        Assert.Equal(env.Bot, auth.GetProperty("token").GetString());
        Assert.Equal(37377, auth.GetProperty("intents").GetInt32());
        Assert.Equal(["discord:dm:42", "discord:ch:53", "discord:ch:53"], receiver.Received.Select(m => m.SessionId));
        Assert.Equal(new IncomingMessage("discord", "7", "42", "discord:dm:42", new("52"), "hello", false),
            receiver.Received[0]);
        Assert.Equal(new ChannelTarget("53"), receiver.Received[1].Target);
        Assert.True(receiver.Received[1].IsGroup);
    }

    [Fact]
    public async Task GuildGateAcceptsBotRoleEveryoneAndDirectMentionsWhileDmsRemainIndependent()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var member = new { user = new { id = "99" }, roles = new[] { "77" } };
        var socket = new FakeSocket(stop, Hello, Ready,
            Dispatch(2, "GUILD_CREATE", new { id = "7", members = new[] { member } }),
            Message(3), Message(4, content: "<@!99> /help", mention: true),
            Message(5, content: "<@&77> hello", role: "77"),
            Message(6, content: "<@&78> deny", role: "78"),
            Message(7, everyone: true, content: "@everyone"),
            Message(8, guild: null, bot: true, content: "dm"),
            Message(9, sender: "99", guild: null, bot: true),
            Dispatch(10, "GUILD_MEMBER_UPDATE", new { guild_id = "7", user = member.user, roles = Array.Empty<string>() }),
            Message(11, content: "<@&77> denied", role: "77"), Reconnect);
        using var channel = Channel(env, stop, true, true, socket);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["/help", "hello", "@everyone", "dm"], receiver.Received.Select(m => m.Text));
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 2)]
    public async Task InvalidSessionResumesOnlyWhenPermitted(bool resumable, int operation)
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var first = new FakeSocket(stop, Hello, Ready, Message(2), new { op = 1 }, new { op = 11 },
            new { op = 9, d = resumable });
        var next = new FakeSocket(stop, Hello, resumable ? Dispatch(3, "RESUMED", new { }) : Ready,
            Message(4, id: "2"), Message(5), Reconnect);
        using var channel = Channel(env, stop, false, false, first, next);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Contains(first.Sent, frame => frame.GetProperty("op").GetInt32() == 1 && frame.Number("d") == 2);
        Assert.Equal(operation, next.Sent[0].Number("op"));
        if (resumable)
        {
            Assert.Equal("session-a", next.Sent[0].Field("d").Text("session_id"));
            Assert.Equal(2, next.Sent[0].Field("d").Number("seq"));
        }
        Assert.Equal(["2", "5"], receiver.Received.Select(m => m.EventId));
    }

    [Fact]
    public async Task HostFailurePropagatesWithoutBlindReconnect()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var socket = new FakeSocket(stop, Hello, Ready, Message(2), Reconnect);
        using var channel = Channel(env, stop, false, false, socket);
        var receiver = new Receiver((_, _) => throw new IOException("Host queue unavailable"));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Single(receiver.Received);
        Assert.True(socket.Disposed);
    }

    [Theory]
    [InlineData("ws://gateway.discord.gg")]
    [InlineData("wss://gateway.discord.gg.example.org")]
    [InlineData("wss://example.org")]
    public async Task RejectsUntrustedGatewayBeforeSendingBotCredential(string url)
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => new { url });
        using var channel = new DiscordChannel(Access, false, false, env.BotVariable, http,
            (_, _) => throw new InvalidOperationException("Unexpected connection"), Task.Delay);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), CancellationToken.None));
    }

    [Fact]
    public async Task RestSendProtectsMentionsPreservesCodeFencesAndGuardsDestinations()
    {
        using var env = new BotEnvironment();
        int id = 100;
        var http = new FakeHttp(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://discord.com/api/v10/channels/53/messages", request.Url.AbsoluteUri);
            Assert.Equal($"Bot {env.Bot}", request.Authorization);
            Assert.Empty(request.Body.Field("allowed_mentions").Field("parse").EnumerateArray());
            string part = request.Body.Text("content")!;
            Assert.InRange(part.Length, 1, 2000);
            Assert.StartsWith("```cs\n", part);
            Assert.EndsWith("```", part);
            return new { id = (++id).ToString() };
        });
        using var channel = new DiscordChannel(Access, false, false, env.BotVariable, http,
            (_, _) => throw new InvalidOperationException("Unexpected connection"), Task.Delay);
        string body = "```cs\n" + new string('a', 2800) + "\n```";
        var receipts = await channel.SendAsync(new("53"), body);
        Assert.Equal(["101", "102"], receipts);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("54"), "deny"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("51", "54"), "deny"));
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task MissingHeartbeatAcknowledgementClosesSocketAndReconnects()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var silent = new SilentSocket();
        var next = new FakeSocket(stop, Hello, Ready, Message(2), Reconnect);
        using var channel = Channel(env, stop, false, false, silent, next);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            channel.RunAsync(receiver, stop.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(silent.Disposed);
        Assert.Equal(1, silent.Heartbeats);
        Assert.Single(receiver.Received);
    }

    private sealed class SilentSocket : WebSocket
    {
        private bool _hello;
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
            if (_hello)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            _hello = true;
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
                Assert.Equal(JsonValueKind.Null, frame.Field("d").ValueKind);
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
