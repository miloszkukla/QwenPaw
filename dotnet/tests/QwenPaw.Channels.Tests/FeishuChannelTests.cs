using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels.Tests;

public sealed class FeishuChannelTests
{
    private static readonly ChannelAccess Access = new(["ou_human"], ["ou_human", "oc_group"]);
    private const string Gateway = "wss://msg-frontier.feishu.cn/ws/v2?device_id=abcd&service_id=777";

    private static FakeHttp Api(BotEnvironment env, string gateway = Gateway) => new(request =>
    {
        Assert.Equal("https", request.Url.Scheme);
        switch (request.Url.AbsolutePath)
        {
            case "/open-apis/auth/v3/tenant_access_token/internal":
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Authorization);
                Assert.Equal(env.Bot, request.Body.GetProperty("app_id").GetString());
                Assert.Equal(env.App, request.Body.GetProperty("app_secret").GetString());
                return new { code = 0, tenant_access_token = env.App + "_access", expire = 7200 };
            case "/callback/ws/endpoint":
                Assert.Null(request.Authorization);
                Assert.Equal(env.Bot, request.Body.GetProperty("AppID").GetString());
                Assert.Equal(env.App, request.Body.GetProperty("AppSecret").GetString());
                return new { code = 0, data = new Dictionary<string, object> { ["URL"] = gateway } };
            case "/open-apis/bot/v3/info":
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("Bearer " + env.App + "_access", request.Authorization);
                return new { code = 0, bot = new { open_id = "ou_bot" } };
            default:
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("Bearer " + env.App + "_access", request.Authorization);
                Assert.DoesNotContain(env.App, request.Body.GetRawText());
                return new { code = 0, data = new { message_id = "om_receipt" } };
        }
    });

    private static FeishuChannel Open(BotEnvironment env, FakeHttp http, Socket? socket = null, bool lark = false) =>
        new(Access, true, true, lark, env.BotVariable, env.AppVariable, http, (uri, _) =>
        {
            Assert.Equal(new Uri(Gateway), uri);
            return Task.FromResult<WebSocket>(socket ?? throw new InvalidOperationException("Unexpected socket."));
        });

    private static byte[] Event(string app, string id, string actor = "ou_human", string chat = "oc_group",
        string kind = "group", bool mention = true, string? thread = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "2.0",
            header = new { app_id = app, event_id = "evt_" + id, event_type = "im.message.receive_v1" },
            @event = new
            {
                sender = new { sender_id = new { open_id = actor }, sender_type = "user" },
                message = new
                {
                    message_type = "text", message_id = "om_" + id, chat_id = chat, chat_type = kind, thread_id = thread,
                    content = JsonSerializer.Serialize(new { text = mention ? "@_user_1 世界" : "hello" }),
                    mentions = mention ? new[] { new { key = "@_user_1", id = new { open_id = "ou_bot" } } } : []
                }
            }
        });

    // Short, independently encoded protobuf fixture with multi-byte integer IDs and field 9.
    [Fact]
    public void PingAndAcknowledgementPreserveBinaryProtocol()
    {
        const string envelope = "08A0B70110950618890620012A0D0A047479706512056576656E74" +
            "2A110A0A6D6573736167655F6964120378797A2A080A0373756D1201312A080A03736571120130" +
            "2A0F0A0874726163655F696412036162634A066F7061717565";
        var frame = FeishuFrame.Decode(Convert.FromHexString(envelope + "42027B7D"));
        Assert.Equal("abc", frame.Headers["trace_id"]);
        Assert.Equal("{}", Encoding.UTF8.GetString(frame.Payload));
        Assert.Equal(envelope + "2A0B0A0662697A5F7274120133420C7B22636F6465223A3230307D",
            Convert.ToHexString(frame.Acknowledge(200, 3)));
        Assert.Equal("0800100018890620002A0C0A0474797065120470696E67", Convert.ToHexString(FeishuFrame.Ping(777)));
    }

    private static byte[] Frame(byte[] payload, int total = 1, int index = 0)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(Convert.FromHexString("0801100218890620012A0D0A047479706512056576656E74" +
            "2A110A0A6D6573736167655F6964120378797A2A080A0373756D1201"));
        writer.Write((byte)('0' + total));
        writer.Write(Convert.FromHexString("2A080A037365711201"));
        writer.Write((byte)('0' + index));
        writer.Write((byte)66);
        writer.Write7BitEncodedInt(payload.Length);
        writer.Write(payload);
        return buffer.ToArray();
    }

    [Fact]
    public async Task ReassemblesEventsAndAllowsBoundThreadReplyInsideCallback()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var payload = Event(env.Bot, "source", thread: "thread1");
        var socket = new Socket(stop,
            Frame(Event("other", "foreign")),
            Frame(Event(env.Bot, "case", actor: "ou_Human")),
            Frame(Event(env.Bot, "wrong", chat: "oc_Group")),
            Frame(Event(env.Bot, "unmentioned", mention: false)),
            Frame(payload[73..], 2, 1), Frame(payload[..73], 2, 0), Frame(payload),
            Frame(Event(env.Bot, "direct", kind: "p2p", mention: false)));
        var http = Api(env);
        using var channel = Open(env, http, socket);
        var handler = new Receiver(async (message, ct) =>
        {
            var receipts = await channel.SendAsync(message.Target, "answer", ct);
            Assert.Equal("om_receipt", Assert.Single(receipts));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(handler, stop.Token));

        Assert.Equal(2, handler.Received.Count);
        Assert.Equal(new IncomingMessage("feishu", "evt_source", "ou_human", "feishu:oc_group:thread:thread1",
            new ChannelTarget("oc_group", "om_source"), "世界", true), handler.Received[0]);
        Assert.Equal(new ChannelTarget("ou_human"), handler.Received[1].Target);
        Assert.False(handler.Received[1].IsGroup);
        Assert.Equal("/open-apis/im/v1/messages/om_source/reply", http.Requests[3].Url.AbsolutePath);
        Assert.True(http.Requests[3].Body.GetProperty("reply_in_thread").GetBoolean());
        Assert.Equal("?receive_id_type=open_id", http.Requests[4].Url.Query);
        Assert.Equal("ou_human", http.Requests[4].Body.GetProperty("receive_id").GetString());
        Assert.Equal(5, http.Requests.Count);
        Assert.Equal("ping", socket.Sent[0].Headers["type"]);
        Assert.Equal(7, socket.Sent.Count - 1);
        Assert.All(socket.Sent.Skip(1), sent => Assert.Equal(200, Code(sent)));
        Assert.True(socket.Disposed);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            channel.SendAsync(new("ou_human", "om_source"), "wrong room"));
    }

    private static int Code(FeishuFrame frame) =>
        JsonSerializer.Deserialize<JsonElement>(frame.Payload).GetProperty("code").GetInt32();

    [Fact]
    public async Task FailedHandoffGetsFailureAckAndCanRetry()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new Socket(stop, Frame(Event(env.Bot, "x", thread: "thread")));
        var retry = new Socket(stop, Frame(Event(env.Bot, "x", thread: "thread")));
        using var channel = new FeishuChannel(Access, true, true, false, env.BotVariable, env.AppVariable,
            Api(env), (_, _) => Task.FromResult<WebSocket>(socket.Disposed ? retry : socket));
        var handler = new Receiver((_, _) => throw new IOException("Host rejected event."));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(handler, stop.Token));
        Assert.Equal(500, Code(socket.Sent.Last()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            channel.SendAsync(new("oc_group", "om_x"), "failed handoff"));
        var accepted = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(accepted, stop.Token));
        Assert.Equal("evt_x", Assert.Single(accepted.Received).EventId);
        Assert.Equal(200, Code(retry.Sent.Last()));
    }

    [Theory]
    [InlineData("wss://feishu.cn.untrusted.invalid/ws?service_id=1")]
    [InlineData("ws://msg-frontier.feishu.cn/ws?service_id=1")]
    [InlineData("wss://msg-frontier.feishu.cn/ws?service_id=x")]
    [InlineData("wss://msg-frontier.feishu.cn/ws?service_id=1&service_id=2")]
    public async Task RejectsUnsafeOrAmbiguousDiscovery(string endpoint)
    {
        using var env = new BotEnvironment();
        using var channel = Open(env, Api(env, endpoint));
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), CancellationToken.None));
    }

    [Fact]
    public async Task ProactiveSendsUseSeparateAppCredentialsAndBoundedChunks()
    {
        using var one = new BotEnvironment();
        using var two = new BotEnvironment();
        var first = Api(one);
        var second = Api(two);
        using var a = Open(one, first);
        using var b = Open(two, second, lark: true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.SendAsync(new("oc_Group"), "denied"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => a.SendAsync(new("oc_group", "om_fake"), "denied"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            a.SendAsync(new("oc_group"), "cancelled", new CancellationToken(true)));
        Assert.Empty(first.Requests);

        Assert.Equal(2, (await a.SendAsync(new("oc_group"), new string('x', 2999) + "🌏")).Count);
        Assert.Single(await b.SendAsync(new("ou_human"), "plain"));
        Assert.Equal(3, first.Requests.Count);
        Assert.Equal(2, second.Requests.Count);
        Assert.All(first.Requests, request => Assert.Equal("open.feishu.cn", request.Url.Host));
        Assert.All(second.Requests, request => Assert.Equal("open.larksuite.com", request.Url.Host));
        Assert.Equal("?receive_id_type=chat_id", first.Requests[1].Url.Query);
        var content = first.Requests[2].Body.GetProperty("content").GetString()!;
        Assert.Equal("🌏", JsonSerializer.Deserialize<JsonElement>(content).GetProperty("text").GetString());
    }

    [Fact]
    public void MalformedFramesAndConflictingFragmentsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => FeishuFrame.Decode([8, 1, 66, 127]));
        Assert.Throws<InvalidDataException>(() => FeishuFrame.Decode([8, 1]));
        var parts = new FeishuFragments();
        Assert.Throws<InvalidDataException>(() => parts.Complete(FeishuFrame.Decode(Frame([0], 2, 2))));
        Assert.False(parts.Complete(FeishuFrame.Decode(Frame([1], 2))));
        Assert.Throws<InvalidDataException>(() => parts.Complete(FeishuFrame.Decode(Frame([2], 2))));
    }

    private sealed class Socket(CancellationTokenSource stop, params byte[][] frames) : WebSocket
    {
        private int _index;
        private int _offset;
        internal List<FeishuFrame> Sent { get; } = [];
        internal bool Disposed { get; private set; }

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_index == frames.Length)
                stop.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            var frame = frames[_index];
            int count = Math.Min(11, frame.Length - _offset);
            frame.AsSpan(_offset, count).CopyTo(buffer.AsSpan());
            _offset += count;
            bool end = _offset == frame.Length;
            if (end)
            {
                _offset = 0;
                _index++;
            }
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, end));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            Assert.Equal(WebSocketMessageType.Binary, messageType);
            Assert.True(endOfMessage);
            Sent.Add(FeishuFrame.Decode(buffer.ToArray()));
            return Task.CompletedTask;
        }

        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => Dispose();
        public override void Dispose() => Disposed = true;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken ct)
            => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken ct)
            => Task.CompletedTask;
    }
}
