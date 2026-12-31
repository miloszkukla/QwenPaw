using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.Channels.Tests;

public sealed class OneBotChannelTests
{
    private static OneBotChannel Open(BotEnvironment env, bool mention = false, bool share = false) =>
        new(new ChannelAccess(["42"], ["42", "group:17"]), 123, requireMention: mention,
            shareSessionInGroup: share, accessTokenVariable: env.BotVariable);

    private static object Group(int id, object message, int sender = 42, int group = 17, int bot = 123) =>
        new { post_type = "message", message_type = "group", message_id = id, user_id = sender,
            self_id = bot, group_id = group, message };

    [Fact]
    public void AuthorizesOneUniversalPeerWithItsOwnCredentialOnly()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env);
        Assert.True(bot.Authorize("Bearer " + env.Bot, "123", "Universal"));
        Assert.True(bot.Authorize("token " + env.Bot, "123", null));
        Assert.False(bot.Authorize("Token " + env.App, "123", "Universal"));
        Assert.False(bot.Authorize("Bearer " + env.Bot, "124", "Universal"));
        Assert.False(bot.Authorize("Bearer " + env.Bot, "123", "Event"));
        Assert.False(bot.Authorize("Basic " + env.Bot, "123", "Universal"));
        Assert.False(bot.Authorize(null, "123", "Universal"));
        Assert.False(bot.Authorize("Bearer " + env.Bot, null, null));
        Assert.Throws<InvalidOperationException>(() =>
            new OneBotChannel(new ChannelAccess([], []), 123, accessTokenVariable: Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public async Task FiltersAndDeduplicatesMessagesWhileHandlerAwaitsEcho()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env, mention: true);
        using var peer = new Peer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var responses = new List<string>();
        var handler = new Receiver(async (message, ct) =>
        {
            var result = await bot.SendAsync(message.Target, "[CQ:at,qq=all] hello", ct);
            responses.Add(Assert.Single(result));
        });
        var run = bot.RunSocketAsync(peer, handler, stop.Token);
        var mentioned = new object[]
        {
            new { type = "at", data = new { qq = "123" } },
            new { type = "text", data = new { text = " hello 世界" } }
        };
        peer.Push(Group(1, mentioned, sender: 41));
        peer.Push(Group(2, mentioned, group: 18));
        peer.Push(Group(3, mentioned, bot: 999));
        peer.Push(Group(4, "[CQ:at,qq=1234] wrong bot"));
        peer.Push(Group(5, "&#91;CQ:at,qq=123&#93; literal"));
        peer.Push(Group(6, mentioned));
        peer.Push(Group(6, mentioned));
        peer.Push(new { post_type = "message", message_type = "private", message_id = -7,
            user_id = "42", self_id = "123", message = "A &amp; B" });
        var group = await peer.SentAsync(stop.Token);
        Assert.Equal("send_group_msg", group.GetProperty("action").GetString());
        var parameters = group.GetProperty("params");
        Assert.Equal(17, parameters.GetProperty("group_id").GetInt64());
        Assert.False(parameters.TryGetProperty("user_id", out _));
        var part = parameters.GetProperty("message")[0];
        Assert.Equal("text", part.GetProperty("type").GetString());
        Assert.Equal("[CQ:at,qq=all] hello", part.GetProperty("data").GetProperty("text").GetString());
        peer.Push(new { echo = "unrelated", retcode = 1, status = "failed" });
        peer.Ack(group, 999);

        var direct = await peer.SentAsync(stop.Token);
        Assert.Equal("send_private_msg", direct.GetProperty("action").GetString());
        Assert.Equal(42, direct.GetProperty("params").GetProperty("user_id").GetInt64());
        Assert.NotEqual(group.GetProperty("echo").GetString(), direct.GetProperty("echo").GetString());
        peer.Ack(direct, 1000);

        // A third accepted event proves both previous callbacks finished in order.
        peer.Push(Group(8, "[CQ:at,qq=123] &#91;question&#93;"));
        await peer.SentAsync(stop.Token);
        Assert.Equal(["999", "1000"], responses);
        Assert.Equal(["onebot:17:42", "onebot:42", "onebot:17:42"], handler.Received.Select(m => m.SessionId));
        Assert.Equal(["hello 世界", "A & B", "[question]"], handler.Received.Select(m => m.Text));
        Assert.Equal("onebot:message:-7", handler.Received[1].EventId);
        Assert.Equal(new ChannelTarget("group:17"), handler.Received[0].Target);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task SharedGroupSessionAndFailedHandoffRetry()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env, share: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var peer = new Peer();
            var handler = new Receiver((_, _) => throw new InvalidOperationException("rejected"));
            var run = bot.RunSocketAsync(peer, handler, stop.Token);
            peer.Push(Group(44, "try"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Equal("onebot:g:17", Assert.Single(handler.Received).SessionId);
        }
    }

    [Fact]
    public async Task DirectMessagesAndGroupsHaveDisjointDestinations()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bot.SendAsync(new("17"), "rejected"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bot.SendAsync(new("group:42"), "rejected"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bot.SendAsync(new("group:017"), "rejected"));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.SendAsync(new("42", "thread"), "rejected"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SendAsync(new("42"), "disconnected"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bot.RunAsync(new Receiver(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task SplitsLongRepliesAndReturnsOrderedReceipts()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env);
        using var peer = new Peer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = bot.RunSocketAsync(peer, new Receiver(), stop.Token);
        var send = bot.SendAsync(new("42"), new string('x', 2999) + "🌐", stop.Token);
        var first = await peer.SentAsync(stop.Token);
        Assert.Equal(2999, Peer.Body(first).Length);
        peer.Ack(first, -10);
        var last = await peer.SentAsync(stop.Token);
        Assert.Equal("🌐", Peer.Body(last));
        peer.Ack(last, 11);
        Assert.Equal(["-10", "11"], await send);
        peer.Close();
        await run;
    }

    [Theory]
    [InlineData("failed", 1)]
    [InlineData("async", 1)]
    public async Task ApiRejectionDoesNotRetryOrLeakConnectionData(string status, int retcode)
    {
        using var env = new BotEnvironment();
        using var bot = Open(env);
        using var peer = new Peer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = bot.RunSocketAsync(peer, new Receiver(), stop.Token);
        var send = bot.SendAsync(new("42"), "request", stop.Token);
        var frame = await peer.SentAsync(stop.Token);
        peer.Push(new { echo = frame.GetProperty("echo").GetString(), status, retcode, wording = env.Bot });
        var failure = await Assert.ThrowsAsync<IOException>(() => send);
        Assert.DoesNotContain(env.Bot, failure.ToString());
        Assert.Equal(1, peer.Count);
        peer.Close();
        await run;
    }

    [Fact]
    public async Task LateEchoCannotSatisfyAnotherRequestAndDisconnectCancelsPendingSend()
    {
        using var env = new BotEnvironment();
        using var bot = Open(env);
        using var peer = new Peer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new CancellationTokenSource();
        var run = bot.RunSocketAsync(peer, new Receiver(), stop.Token);
        var first = bot.SendAsync(new("42"), "first", request.Token);
        var expired = await peer.SentAsync(stop.Token);
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = bot.SendAsync(new("42"), "second", stop.Token);
        await peer.SentAsync(stop.Token);
        peer.Ack(expired, 19);
        peer.Close();
        await run;
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.Equal(2, peer.Count);
    }

    [Fact]
    public async Task UnknownDeliveryTimesOutWithoutReplay()
    {
        using var env = new BotEnvironment();
        using var bot = new OneBotChannel(new ChannelAccess(["42"], ["42"]), 123,
            accessTokenVariable: env.BotVariable, apiTimeout: TimeSpan.FromMilliseconds(100));
        using var peer = new Peer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = bot.RunSocketAsync(peer, new Receiver(), stop.Token);
        await Assert.ThrowsAsync<TimeoutException>(() => bot.SendAsync(new("42"), "timeout", stop.Token));
        Assert.Equal(1, peer.Count);
        peer.Close();
        await run;
    }

    private sealed class Peer : WebSocket
    {
        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<JsonElement> _outbound = Channel.CreateUnbounded<JsonElement>();
        private ReadOnlyMemory<byte> _frame;
        public int Count { get; private set; }

        public void Push(object frame) => _inbound.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(frame));
        public void Close() => _inbound.Writer.TryComplete();
        public void Ack(JsonElement frame, long id) =>
            Push(new { echo = frame.GetProperty("echo").GetString(), status = "ok", retcode = 0,
                data = new { message_id = id } });
        public static string Body(JsonElement frame) =>
            frame.GetProperty("params").GetProperty("message")[0].GetProperty("data").GetProperty("text").GetString()!;
        public ValueTask<JsonElement> SentAsync(CancellationToken token) => _outbound.Reader.ReadAsync(token);

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frame.IsEmpty)
            {
                if (!await _inbound.Reader.WaitToReadAsync(cancellationToken))
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                _frame = await _inbound.Reader.ReadAsync(cancellationToken);
            }

            var count = Math.Min(7, Math.Min(_frame.Length, buffer.Count));
            _frame[..count].CopyTo(buffer.AsMemory());
            _frame = _frame[count..];
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, _frame.IsEmpty);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(WebSocketMessageType.Text, messageType);
            Assert.True(endOfMessage);
            Count++;
            _outbound.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
            return Task.CompletedTask;
        }

        public override WebSocketState State => WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Close();
        public override void Dispose() => Close();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => Task.CompletedTask;
    }
}
