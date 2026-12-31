using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace QwenPaw.Channels.Tests;

public sealed class WeComChannelTests
{
    private static readonly ChannelAccess Access = new(["alice"], ["team", "chat", "alice"]);

    private static WeComChannel Create(BotEnvironment env, Peer peer, int heartbeat = 30_000, int timeout = 5000,
        TimeProvider? clock = null) =>
        new(Access, env.BotVariable, env.AppVariable, null, (url, _) =>
        {
            Assert.Equal("wss://openws.work.weixin.qq.com/", url.AbsoluteUri);
            return Task.FromResult<WebSocket>(peer);
        }, TimeSpan.FromMilliseconds(heartbeat), TimeSpan.FromMilliseconds(timeout), clock);

    private static object Message(string id, string text = "hello", bool group = true, string? bot = null,
        string sender = "alice", string? chat = "team", string kind = "text")
    {
        var body = new Dictionary<string, object?>
        {
            ["msgid"] = id, ["msgtype"] = kind, ["chattype"] = group ? "group" : "single",
            ["from"] = new { userid = sender }, [kind] = new { content = text }
        };
        if (bot != null)
            body["aibotid"] = bot;
        if (chat != null)
            body["chatid"] = chat;
        return new { cmd = "aibot_msg_callback", headers = new { req_id = "callback-" + id }, body };
    }

    private static string Id(JsonElement frame) => frame.GetProperty("headers").GetProperty("req_id").GetString()!;

    private static async Task AuthenticateAsync(WeComChannel channel, Peer peer, CancellationToken token)
    {
        var request = await peer.SentAsync(token);
        Assert.Equal("aibot_subscribe", request.GetProperty("cmd").GetString());
        peer.Ack(request);
        while (!channel.IsConnected)
            await Task.Delay(1, token);
    }

    [Fact]
    public async Task CorrelatesSubscriptionBeforeAdmittingCallbacksAndDoesNotExposeFailureBody()
    {
        using var env = new BotEnvironment();
        using var peer = new Peer();
        using var channel = Create(env, peer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiver = new Receiver();
        var run = channel.RunAsync(receiver, stop.Token);
        var request = await peer.SentAsync(stop.Token);
        Assert.Equal("aibot_subscribe", request.GetProperty("cmd").GetString());
        Assert.StartsWith("aibot_subscribe_", Id(request));
        Assert.Equal(env.Bot, request.GetProperty("body").GetProperty("bot_id").GetString());
        Assert.Equal(env.App, request.GetProperty("body").GetProperty("secret").GetString());
        Assert.False(channel.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendAsync(new("team"), "no"));
        peer.Push(new { headers = new { req_id = "aibot_subscribe_wrong" }, errcode = 0 });
        peer.Push(Message("early"));
        peer.Push(new { headers = new { req_id = Id(request) }, errcode = 40001, errmsg = env.App });
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => run);
        Assert.DoesNotContain(env.App, error.ToString());
        Assert.Empty(receiver.Received);
        Assert.True(peer.Disposed);
    }

    [Fact]
    public async Task HandlerCanAwaitNativeReplyAndPreservesSenderRoutingAndMentions()
    {
        using var env = new BotEnvironment();
        using var peer = new Peer();
        using var channel = Create(env, peer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receipts = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new Receiver(async (message, ct) =>
        {
            receipts.Add(Assert.Single(await channel.SendAsync(message.Target, "answer", ct)));
            if (receipts.Count == 3)
                done.SetResult();
        });
        var run = channel.RunAsync(receiver, stop.Token);
        await AuthenticateAsync(channel, peer, stop.Token);
        peer.Push(Message("wrong-user", sender: "Alice"));
        peer.Push(Message("wrong-chat", chat: "Team"));
        peer.Push(Message("wrong-bot", bot: "not-me"));
        peer.Push(Message("not-text", kind: "image"));
        peer.Push(Message("no-group", chat: null));
        peer.Push(Message("group", " @Paw /help @Paw ", bot: env.Bot));
        peer.Push(Message("group", "duplicate"));
        peer.Push(Message("regular", "@Paw hello 世界"));
        peer.Push(Message("direct", "private", group: false, chat: "chat"));
        foreach (var id in new[] { "group", "regular", "direct" })
        {
            var reply = await peer.SentAsync(stop.Token);
            Assert.Equal("aibot_respond_msg", reply.GetProperty("cmd").GetString());
            Assert.Equal("callback-" + id, Id(reply));
            var body = reply.GetProperty("body");
            Assert.Equal("stream", body.GetProperty("msgtype").GetString());
            Assert.False(body.TryGetProperty("chatid", out _));
            var stream = body.GetProperty("stream");
            Assert.True(stream.GetProperty("finish").GetBoolean());
            Assert.Equal("answer", stream.GetProperty("content").GetString());
            peer.Push(new { headers = new { req_id = "unrelated" }, errcode = 1 });
            peer.Ack(reply, "sent-" + id);
        }
        await done.Task.WaitAsync(stop.Token);
        Assert.Equal(["sent-group", "sent-regular", "sent-direct"], receipts);
        Assert.Equal(["wecom:group:team", "wecom:group:team", "wecom:alice"],
            receiver.Received.Select(m => m.SessionId));
        Assert.Equal(["/help", "@Paw hello 世界", "private"], receiver.Received.Select(m => m.Text));
        Assert.All(receiver.Received, m => Assert.Equal("alice", m.SenderId));
        var direct = receiver.Received.Last();
        Assert.False(direct.IsGroup);
        Assert.Equal("wecom:direct", direct.EventId);
        Assert.Equal("chat", direct.Target.ConversationId);
        Assert.NotEqual("callback-direct", direct.Target.ThreadId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            channel.SendAsync(direct.Target with { ConversationId = "team" }, "forged", stop.Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(channel.IsConnected);
        Assert.True(peer.Disposed);
    }

    [Fact]
    public async Task ProactiveMarkdownUsesFreshIdsAndOrderedChunkAcknowledgements()
    {
        using var env = new BotEnvironment();
        using var peer = new Peer();
        using var channel = Create(env, peer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = channel.RunAsync(new Receiver(), stop.Token);
        await AuthenticateAsync(channel, peer, stop.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("Team"), "denied"));
        var content = new string('x', 2999) + "🙌";
        var send = channel.SendAsync(new("team"), content, stop.Token);
        var first = await peer.SentAsync(stop.Token);
        Assert.Equal("aibot_send_msg", first.GetProperty("cmd").GetString());
        Assert.StartsWith("aibot_send_msg_", Id(first));
        var body = first.GetProperty("body");
        Assert.Equal("team", body.GetProperty("chatid").GetString());
        Assert.Equal("markdown", body.GetProperty("msgtype").GetString());
        Assert.Equal(content[..2999], body.GetProperty("markdown").GetProperty("content").GetString());
        peer.Ack(first, "one");
        var second = await peer.SentAsync(stop.Token);
        Assert.Equal("🙌", second.GetProperty("body").GetProperty("markdown").GetProperty("content").GetString());
        Assert.NotEqual(Id(first), Id(second));
        peer.Ack(second);
        Assert.Equal(["one", Id(second)], await send);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task HeartbeatKeepsRunningDuringDeliveryAndUnrelatedAcksAreIgnored()
    {
        using var env = new BotEnvironment();
        using var peer = new Peer();
        var clock = new HeartbeatClock();
        using var channel = Create(env, peer, clock: clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = channel.RunAsync(new Receiver(), stop.Token);
        await AuthenticateAsync(channel, peer, stop.Token);
        var send = channel.SendAsync(new("alice"), "hello", stop.Token);
        var delivery = await peer.SentAsync(stop.Token);
        Assert.False(send.IsCompleted);
        await clock.TickAsync(stop.Token);
        var ping = await peer.SentAsync(stop.Token);
        Assert.Equal("ping", ping.GetProperty("cmd").GetString());
        Assert.StartsWith("ping_", Id(ping));
        Assert.False(ping.TryGetProperty("body", out _));
        peer.Ack(ping);
        peer.Push(new { headers = new { req_id = Id(delivery) }, errcode = 41, errmsg = env.App });
        var error = await Assert.ThrowsAsync<IOException>(() => send);
        Assert.DoesNotContain(env.App, error.ToString());
        channel.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(channel.IsConnected);
    }

    [Fact]
    public async Task CanceledCallbackCannotReuseItsRequestIdAndMissingDirectChatUsesSender()
    {
        using var env = new BotEnvironment();
        using var peer = new Peer();
        using var channel = Create(env, peer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new TaskCompletionSource<IncomingMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new Receiver((message, _) =>
        {
            received.SetResult(message);
            return Task.CompletedTask;
        });
        var run = channel.RunAsync(receiver, stop.Token);
        await AuthenticateAsync(channel, peer, stop.Token);
        peer.Push(Message("voice", "transcript", group: false, chat: null, kind: "voice"));
        var message = await received.Task.WaitAsync(stop.Token);
        Assert.Equal("transcript", message.Text);
        Assert.Equal("alice", message.Target.ConversationId);
        using var cancel = new CancellationTokenSource();
        var send = channel.SendAsync(message.Target, "first", cancel.Token);
        var frame = await peer.SentAsync(stop.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendAsync(message.Target, "second", stop.Token));
        var different = channel.SendAsync(new("alice"), "new", stop.Token);
        await peer.SentAsync(stop.Token);
        peer.Ack(frame);
        peer.Close();
        await Assert.ThrowsAsync<IOException>(() => different);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task MissedHeartbeatsReplaceTheConnectionAndExpireItsReplyTargets()
    {
        using var env = new BotEnvironment();
        using var first = new Peer();
        using var next = new Peer();
        using var channel = new WeComChannel(Access, env.BotVariable, env.AppVariable, null,
            (_, _) => Task.FromResult<WebSocket>(first.Disposed ? next : first),
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepted = new TaskCompletionSource<ChannelTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new Receiver((message, _) =>
        {
            accepted.SetResult(message.Target);
            return Task.CompletedTask;
        });
        var run = channel.RunAsync(receiver, stop.Token);
        await AuthenticateAsync(channel, first, stop.Token);
        first.Push(Message("initial"));
        var route = await accepted.Task.WaitAsync(stop.Token);
        var ping = await first.SentAsync(stop.Token);
        var retry = await first.SentAsync(stop.Token);
        Assert.StartsWith("ping_", Id(ping));
        Assert.StartsWith("ping_", Id(retry));
        Assert.NotEqual(Id(ping), Id(retry));
        await AuthenticateAsync(channel, next, stop.Token);
        Assert.True(first.Disposed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendAsync(route, "expired", stop.Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public void RequiresBothCredentialsAndSecureGateway()
    {
        using var env = new BotEnvironment();
        var missing = "WECOM_TEST_" + Guid.NewGuid().ToString("N");
        Assert.Throws<InvalidOperationException>(() => new WeComChannel(Access, env.BotVariable, missing));
        Assert.Throws<InvalidOperationException>(() => new WeComChannel(Access, missing, env.AppVariable));
        Assert.Throws<ArgumentException>(() =>
            new WeComChannel(Access, env.BotVariable, env.AppVariable, new Uri("ws://insecure.invalid")));
    }

    // Let the test hold a delivery open across exactly one tick, even on a busy build host.
    private sealed class HeartbeatClock : TimeProvider
    {
        private readonly TaskCompletionSource<ITimer> _timer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), period);
            Assert.Equal(period, dueTime);
            var timer = System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.SetResult(timer);
            return timer;
        }

        internal async Task TickAsync(CancellationToken token) =>
            Assert.True((await _timer.Task.WaitAsync(token)).Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }

    private sealed class Peer : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<JsonElement> _outgoing = Channel.CreateUnbounded<JsonElement>();
        private ReadOnlyMemory<byte> _frame;
        internal bool Disposed { get; private set; }

        internal void Push(object frame) => _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(frame));
        internal void Ack(JsonElement frame, string? msgid = null) =>
            Push(new { headers = new { req_id = Id(frame) }, errcode = 0, body = new { msgid } });
        internal ValueTask<JsonElement> SentAsync(CancellationToken token) => _outgoing.Reader.ReadAsync(token);
        internal void Close() => _incoming.Writer.TryComplete();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frame.IsEmpty)
            {
                if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                _frame = await _incoming.Reader.ReadAsync(cancellationToken);
            }
            int size = Math.Min(11, Math.Min(_frame.Length, buffer.Count));
            _frame[..size].CopyTo(buffer.AsMemory());
            _frame = _frame[size..];
            return new WebSocketReceiveResult(size, WebSocketMessageType.Text, _frame.IsEmpty);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(WebSocketMessageType.Text, type);
            Assert.True(endOfMessage);
            _outgoing.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
            return Task.CompletedTask;
        }

        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Close();
        public override void Dispose()
        {
            Disposed = true;
            Close();
        }

        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
