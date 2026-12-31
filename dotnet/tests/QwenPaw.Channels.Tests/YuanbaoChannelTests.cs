using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static QwenPaw.Channels.YuanbaoFrame;

namespace QwenPaw.Channels.Tests;

public class YuanbaoChannelTests
{
    private const string Sender = "native-user-12345678";
    private const string Bot = "native-bot";
    private const string DirectId = "dm:" + Sender;
    private const string GroupId = "group:family";
    private static readonly ChannelAccess AccessList = new([Sender, "bot_other"], [DirectId, GroupId]);

    private static FakeHttp Token() => new(_ =>
        new { code = 0, data = new { bot_id = Bot, token = "fresh-token", source = "bot" } });

    private static YuanbaoChannel Create(BotEnvironment env, Gateway socket, FakeHttp? http = null) =>
        new(AccessList, true, env.BotVariable, env.AppVariable, http ?? Token(), (url, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal("wss://bot-wss.yuanbao.tencent.com/wss/connection", url.AbsoluteUri);
            return Task.FromResult<WebSocket>(socket);
        });

    private static YuanbaoFrame Push(string id, string sender = Sender, string? group = null,
        string mention = Bot, bool automated = false, string recipient = Bot)
    {
        var payload = new
        {
            callback_command = group == null ? "C2C.AfterSendMsg" : "Group.AfterSendMsg",
            from_account = sender, sender_nickname = Sender, to_account = recipient,
            group_code = group, msg_id = id, cloud_custom_data = "{\"quote\":{\"desc\":\"prior\"}}",
            msg_body = new object[]
            {
                new { msg_type = "TIMCustomElem", msg_content = new
                    { data = JsonSerializer.Serialize(new { elem_type = 1002, user_id = mention }) } },
                new { msg_type = "TIMTextElem", msg_content = new
                    { text = "@native-bot 早上好", data = automated ? "{\"elem_type\":1013}" : "" } }
            }
        };
        return new(2, "native.push", Business, id, JsonSerializer.SerializeToUtf8Bytes(payload), true);
    }

    [Fact]
    public void FollowsBundledFieldNumbersAndRejectsMalformedProtobuf()
    {
        Assert.Equal("0A057962426F74120B0A01751203626F741A01741A0452023136",
            Convert.ToHexString(Bind("u", "bot", "t").Data));
        var ack = Decode(Convert.FromHexString("0A0F080312016118112201622A01635007"));
        Assert.Equal((3, "a", "b", "c", 7), (ack.Type, ack.Command, ack.Id, ack.Module, ack.Status));
        Assert.Throws<InvalidDataException>(() => Decode([10, 5, 0]));
        Assert.Throws<InvalidDataException>(() => Decode([10, 3, 18, 1, 255]));
        Assert.Throws<InvalidDataException>(() => Decode(new byte[Limit + 1]));
        Assert.Throws<InvalidDataException>(() => new Fields([8, 1, 8, 2]));
    }

    [Fact]
    public async Task SignsBindsFiltersAndRepliesToFullNativeIdsFromTheHandler()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new Gateway { Confirm = true };
        using var http = Token();
        using var channel = Create(env, socket, http);
        var receipts = new List<string>();
        var handler = new Receiver(async (message, ct) =>
        {
            Assert.True(channel.IsConnected);
            Assert.Equal(Sender, message.SenderId);
            Assert.Equal("yuanbao:" + message.Target.ConversationId, message.SessionId);
            Assert.Equal("[quoted message: prior]\n早上好", message.Text);
            Assert.NotNull(message.Target.ThreadId);
            Assert.Contains(socket.Sent, frame => frame.Type == 3 && frame.Id == message.EventId);
            var changed = new ChannelTarget(message.IsGroup ? DirectId : GroupId, message.Target.ThreadId);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(changed, "blocked", ct));
            receipts.AddRange(await channel.SendAsync(message.Target, message.IsGroup ? "group reply" : "个人回复", ct));
            if (message.IsGroup) stop.Cancel();
        });

        var run = channel.RunAsync(handler, stop.Token);
        socket.Enqueue(Push("wrong-sender", "other-12345678", "family"));
        socket.Enqueue(Push("wrong-chat", group: "Family"));
        socket.Enqueue(Push("wrong-mention", group: "family", mention: "other"));
        socket.Enqueue(Push("wrong-recipient", recipient: "other"));
        socket.Enqueue(Push("bot", "bot_other", "family"));
        socket.Enqueue(Push("automated", automated: true));
        socket.Enqueue(Push("malformed") with { Data = [123] });
        socket.Enqueue(Push("direct"));
        socket.Enqueue(Push("direct"));
        socket.Enqueue(Push("group", group: "family"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(channel.IsConnected);
        Assert.True(socket.Disposed);
        Assert.Equal([DirectId, GroupId], handler.Received.Select(m => m.Target.ConversationId));
        Assert.Equal(10, socket.Sent.Count(f => f.Type == 3));
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://bot.yuanbao.tencent.com/api/v5/robotLogic/sign-token", request.Url.AbsoluteUri);
        Assert.Null(request.Authorization);
        var body = request.Body;
        string nonce = body.GetProperty("nonce").GetString()!;
        string timestamp = body.GetProperty("timestamp").GetString()!;
        Assert.Matches("^[a-f0-9]{32}$", nonce);
        Assert.EndsWith("+08:00", timestamp);
        Assert.Equal(env.Bot, body.GetProperty("app_key").GetString());
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(env.App),
            Encoding.UTF8.GetBytes(nonce + timestamp + env.Bot + env.App));
        Assert.Equal(Convert.ToHexStringLower(signature), body.GetProperty("signature").GetString());
        Assert.DoesNotContain(env.App, body.GetRawText());
        var bind = Assert.Single(socket.Sent, frame => frame.Command == "auth-bind");
        var auth = new Fields(new Fields(bind.Data).Bytes(2));
        Assert.Equal((Bot, "bot", "fresh-token"), (auth.Text(1), auth.Text(2), auth.Text(3)));
        var sends = socket.Sent.Where(frame => frame.Type == 0 && frame.Module == Business).ToArray();
        Assert.Equal(receipts, sends.Select(frame => frame.Id));
        Assert.Collection(sends, frame => Verify(frame, false, Sender, "个人回复"),
            frame => Verify(frame, true, "family", "group reply"));
    }

    private static void Verify(YuanbaoFrame frame, bool group, string destination, string text)
    {
        Assert.Equal(group ? "send_group_message" : "send_c2c_message", frame.Command);
        var body = new Fields(frame.Data);
        Assert.Equal(destination, body.Text(2));
        Assert.Equal(Bot, body.Text(3));
        var element = new Fields(body.Bytes(group ? 6 : 5));
        Assert.Equal("TIMTextElem", element.Text(1));
        Assert.Equal(text, new Fields(element.Bytes(2)).Text(1));
    }

    [Theory]
    [InlineData(0, 13)]
    [InlineData(7, 0)]
    public async Task RequiresMatchingCommandIdAndBothSuccessCodes(int status, byte code)
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new Gateway();
        using var channel = Create(env, socket);
        var run = channel.RunAsync(new Receiver(), stop.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("group:Family"), "no"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new(GroupId, "unknown"), "no"));
        var send = channel.SendAsync(new(DirectId), "first");
        var frame = Assert.Single(socket.Sent, f => f.Command == Direct);
        socket.Enqueue(new(1, Direct, Business, "wrong-id", []));
        socket.Enqueue(new(1, Group, Business, frame.Id, []));
        socket.Enqueue(new(1, Direct, Business, frame.Id, [8, code], Status: status));
        var error = await Assert.ThrowsAsync<IOException>(() => send);
        Assert.Contains("rejected", error.Message);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task CallerCanCancelOneSendAndKickoutFailsOtherPendingSends()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new Gateway();
        using var channel = Create(env, socket);
        using var cancel = new CancellationTokenSource();
        var run = channel.RunAsync(new Receiver(), stop.Token);
        var first = channel.SendAsync(new(DirectId), "one", cancel.Token);
        var second = channel.SendAsync(new(GroupId), "two");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        socket.Enqueue(new(2, "kickout", Access, "kick", [], true));
        await Assert.ThrowsAsync<IOException>(() => run);
        var error = await Assert.ThrowsAsync<IOException>(() => second);
        Assert.Contains("unknown", error.Message);
        Assert.Contains(socket.Sent, f => f.Type == 3 && f.Id == "kick");
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendAsync(new(GroupId), "three"));
    }

    [Fact]
    public async Task RejectsInvalidCredentialsWithoutReturningRemoteDetails()
    {
        using var env = new BotEnvironment();
        using var socket = new Gateway();
        using var http = new FakeHttp(_ => new { code = 17, message = env.App });
        using var channel = Create(env, socket, http);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            channel.RunAsync(new Receiver(), CancellationToken.None));
        Assert.DoesNotContain(env.App, error.ToString());
        Assert.Empty(socket.Sent);
        socket.AuthStatus = 9;
        using var another = Create(env, socket);
        await Assert.ThrowsAsync<IOException>(() => another.RunAsync(new Receiver(), CancellationToken.None));
        Assert.False(another.IsConnected);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task RejectedCallbackAllowsRedeliveryOnAFreshConnectionWithANewRoute()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = new Gateway();
        using var second = new Gateway { Confirm = true };
        var sockets = new Queue<WebSocket>([first, second]);
        using var http = Token();
        using var channel = new YuanbaoChannel(AccessList, true, env.BotVariable, env.AppVariable,
            http, (_, _) => Task.FromResult(sockets.Dequeue()));
        var rejected = new Receiver((_, _) => throw new InvalidOperationException("host unavailable"));
        var run = channel.RunAsync(rejected, stop.Token);
        var push = Push("retry") with
        {
            Data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                callback_command = "C2C.AfterSendMsg", from_account = Sender, msg_key = "key",
                msg_body = new[] { new { msg_type = "TIMTextElem", msg_content = "plain text" } }
            })
        };
        first.Enqueue(push);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal("host unavailable", failure.Message);
        var prior = Assert.Single(rejected.Received);
        Assert.Contains(first.Sent, f => f.Type == 3 && f.Id == "retry");
        var handler = new Receiver(async (message, ct) =>
        {
            Assert.Equal(("key", "plain text"), (message.EventId, message.Text));
            Assert.NotEqual(prior.Target, message.Target);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(prior.Target, "old", ct));
            var receipts = await channel.SendAsync(message.Target, new string('a', 2799) + "🦊", ct);
            Assert.Equal(2, receipts.Count);
            stop.Cancel();
        });
        var retry = channel.RunAsync(handler, stop.Token);
        second.Enqueue(push);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        Assert.Single(handler.Received);
        Assert.Equal(2, http.Requests.Count);
        Assert.Collection(second.Sent.Where(f => f.Command == Direct),
            f => Verify(f, false, Sender, new string('a', 2799)),
            f => Verify(f, false, Sender, "🦊"));
    }

    private sealed class Gateway : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private byte[]? _frame;
        private int _offset;
        internal ConcurrentQueue<YuanbaoFrame> Sent { get; } = new();
        internal bool Confirm { get; init; }
        internal int AuthStatus { get; set; }
        internal bool Disposed { get; private set; }

        internal void Enqueue(YuanbaoFrame frame) => Assert.True(_incoming.Writer.TryWrite(frame.Encode(1)));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(WebSocketMessageType.Binary, messageType);
            Assert.True(endOfMessage);
            var frame = Decode(buffer.ToArray());
            Sent.Enqueue(frame);
            if (frame.Type == 0 && (frame.Command == "auth-bind" || Confirm))
                Enqueue(new(1, frame.Command, frame.Module, frame.Id, [18, 2, 111, 107], Status: AuthStatus));
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            _frame ??= await _incoming.Reader.ReadAsync(cancellationToken);
            int count = Math.Min(7, _frame.Length - _offset);
            _frame.AsSpan(_offset, count).CopyTo(buffer.AsSpan());
            _offset += count;
            bool end = _offset == _frame.Length;
            if (end)
            {
                _frame = null;
                _offset = 0;
            }
            return new(count, WebSocketMessageType.Binary, end);
        }

        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Dispose();
        public override void Dispose() => Disposed = true;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
