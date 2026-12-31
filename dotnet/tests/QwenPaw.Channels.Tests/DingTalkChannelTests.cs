using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels.Tests;

public sealed class DingTalkChannelTests
{
    private const string Api = "https://api.dingtalk.com/v1.0/";
    private const string Endpoint = "wss://wss-open-connection.dingtalk.com:443/connect";
    private const string Topic = "/v1.0/im/bot/messages/get";
    private const string Conversation = "cid-0123456789";
    private static readonly ChannelAccess Access = new(["ding1234"], ["dm:staff-one", "group:" + Conversation]);

    private static DingTalkChannel Open(BotEnvironment env, HttpMessageHandler http,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null, bool shared = false,
        string? robot = null) =>
        new(Access, true, shared, env.BotVariable, env.AppVariable, robot ?? env.BotVariable + "_ROBOT",
            http, connect ?? ((_, _) => throw new InvalidOperationException("Unexpected connection.")));

    private static object Frame(string frameId, string msgId, bool group = false, bool mention = false,
        string sender = "ding1234", string? staff = "staff-one", string conversation = Conversation,
        string? robotCode = null, string msgtype = "text", bool isBot = false) => new
    {
        type = "CALLBACK",
        headers = new { topic = Topic, messageId = frameId },
        data = JsonSerializer.Serialize(new
        {
            msgId, msgtype, senderId = sender, senderStaffId = staff, conversationId = conversation,
            conversationType = group ? "2" : "1", isInAtList = mention, robotCode, isBot,
            text = new { content = "  hello 🙂  " }
        })
    };

    [Fact]
    public async Task StreamSubscriptionAcksByFrameAndDeliversOnceByMessageId()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var ping = new { type = "SYSTEM", headers = new { topic = "ping", messageId = "ping-1" }, data = "{\"opaque\":42}" };
        var socket = new FakeSocket(stop, ping,
            Frame("1", "m1", sender: "Ding1234"), Frame("2", "m2", staff: "staff-Two"),
            Frame("3", "m3", group: true), Frame("4", "m4", group: true, mention: true, conversation: "other"),
            Frame("5", "m5", staff: null), Frame("6", "m6", isBot: true), Frame("7", "m7", msgtype: "picture"),
            Frame("8", "m8", robotCode: "different"), Frame("9", "m9", robotCode: env.Bot),
            Frame("10", "m9"), Frame("11", "m11", group: true, mention: true, staff: null));

        var http = new FakeHttp(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Api + "gateway/connections/open", request.Url.AbsoluteUri);
            Assert.Equal(env.Bot, request.Body.GetProperty("clientId").GetString());
            Assert.Equal(env.App, request.Body.GetProperty("clientSecret").GetString());
            var subscription = Assert.Single(request.Body.GetProperty("subscriptions").EnumerateArray());
            Assert.Equal("CALLBACK", subscription.GetProperty("type").GetString());
            Assert.Equal(Topic, subscription.GetProperty("topic").GetString());
            return new { endpoint = Endpoint, ticket = "one+/=use" };
        });
        using var channel = Open(env, http, (uri, _) =>
        {
            Assert.Equal("/connect", uri.AbsolutePath);
            Assert.Equal("?ticket=one%2B%2F%3Duse", uri.Query);
            return Task.FromResult<WebSocket>(socket);
        });
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.True(socket.Disposed);
        Assert.Equal(2, receiver.Received.Count);
        Assert.Equal(new IncomingMessage("dingtalk", "m9", "ding1234", "23456789",
            new("dm:staff-one"), "hello 🙂", false), receiver.Received[0]);
        Assert.Equal(new ChannelTarget("group:" + Conversation), receiver.Received[1].Target);
        Assert.True(receiver.Received[1].IsGroup);
        Assert.Equal(12, socket.Sent.Count);
        Assert.Equal(ping.data, socket.Sent[0].GetProperty("data").GetString());
        for (int i = 1; i < socket.Sent.Count; i++)
        {
            var ack = socket.Sent[i];
            Assert.Equal(200, ack.GetProperty("code").GetInt32());
            Assert.Equal(i.ToString(), ack.GetProperty("headers").GetProperty("messageId").GetString());
            using var data = JsonDocument.Parse(ack.GetProperty("data").GetString()!);
            Assert.Equal("ok", data.RootElement.GetProperty("response").GetString());
        }
    }

    [Fact]
    public async Task HostRejectionLeavesMessageUnacknowledgedAndAvailableOnRestart()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        var frame = Frame("1", "m1", group: true, mention: true);
        var first = new FakeSocket(stop, frame);
        var second = new FakeSocket(stop, frame);
        var sockets = new Queue<WebSocket>([first, second]);
        var http = new FakeHttp(_ => new { endpoint = Endpoint, ticket = Guid.NewGuid().ToString("N") });
        using var channel = Open(env, http, (_, _) => Task.FromResult(sockets.Dequeue()), shared: true);
        var failed = new Receiver((_, _) => throw new IOException("Host unavailable."));
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(failed, stop.Token));
        Assert.Empty(first.Sent);
        Assert.True(first.Disposed);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal("2e70eb0ca437907b", Assert.Single(receiver.Received).SessionId);
        Assert.Single(second.Sent);
    }

    [Theory]
    [InlineData("ws://wss-open-connection.dingtalk.com/connect")]
    [InlineData("wss://dingtalk.com.evil.example.org/connect")]
    [InlineData("wss://user@host.dingtalk.com/connect")]
    [InlineData("wss://host.dingtalk.com/connect?ticket=other")]
    public async Task RefusesUntrustedGatewayBeforeAttachingTicket(string endpoint)
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => new { endpoint, ticket = env.App });
        using var channel = Open(env, http);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => channel.RunAsync(new Receiver(), default));
        Assert.DoesNotContain(env.App, error.ToString());
    }

    private sealed class RobotApi(Func<string, JsonElement, object> deliver) : HttpMessageHandler
    {
        public int AuthCount { get; private set; }
        public List<JsonElement> Messages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            string url = request.RequestUri!.AbsoluteUri;
            if (url == Api + "oauth2/accessToken")
            {
                AuthCount++;
                Assert.False(request.Headers.Contains("x-acs-dingtalk-access-token"));
                Assert.False(string.IsNullOrEmpty(body.GetProperty("appKey").GetString()));
                Assert.False(string.IsNullOrEmpty(body.GetProperty("appSecret").GetString()));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { accessToken = "access-" + AuthCount, expireIn = 7200 })
                };
            }

            Assert.Equal("access-" + AuthCount, Assert.Single(request.Headers.GetValues("x-acs-dingtalk-access-token")));
            Messages.Add(body);
            var response = deliver(url, body);
            return response is HttpStatusCode code ? new HttpResponseMessage(code)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }

    [Fact]
    public async Task SendsDirectAndGroupTextWithNativeReceiptsAndInstanceToken()
    {
        using var env = new BotEnvironment();
        int count = 0;
        var http = new RobotApi((url, body) =>
        {
            Assert.Equal(env.Bot, body.GetProperty("robotCode").GetString());
            Assert.Equal("sampleText", body.GetProperty("msgKey").GetString());
            if (count < 2)
            {
                Assert.Equal(Api + "robot/oToMessages/batchSend", url);
                Assert.Equal("staff-one", Assert.Single(body.GetProperty("userIds").EnumerateArray()).GetString());
                Assert.False(body.TryGetProperty("openConversationId", out _));
            }
            else
            {
                Assert.Equal(Api + "robot/groupMessages/send", url);
                Assert.Equal(Conversation, body.GetProperty("openConversationId").GetString());
                Assert.False(body.TryGetProperty("userIds", out _));
            }
            return new { processQueryKey = "receipt-" + ++count };
        });
        using var channel = Open(env, http);
        string text = new string('a', 1799) + "🙂b";
        Assert.Equal(["receipt-1", "receipt-2"], await channel.SendAsync(new("dm:staff-one"), text));
        Assert.Equal(["receipt-3"], await channel.SendAsync(new("group:" + Conversation), "group text"));
        Assert.Equal(1, http.AuthCount);
        Assert.Equal(text + "group text", string.Concat(http.Messages.Select(m =>
            JsonSerializer.Deserialize<JsonElement>(m.GetProperty("msgParam").GetString()!).GetProperty("content").GetString())));
    }

    [Fact]
    public async Task UnauthorizedResponseInvalidatesOnlyThisBotAndNeverResends()
    {
        using var env = new BotEnvironment();
        using var custom = new BotEnvironment();
        int calls = 0;
        var http = new RobotApi((_, body) =>
        {
            Assert.Equal(custom.Bot, body.GetProperty("robotCode").GetString());
            return ++calls == 1 ? HttpStatusCode.Unauthorized : new { processQueryKey = "accepted" };
        });
        using var channel = Open(env, http, robot: custom.BotVariable);
        await Assert.ThrowsAsync<HttpRequestException>(() => channel.SendAsync(new("dm:staff-one"), "one"));
        Assert.Single(http.Messages);
        Assert.Equal(["accepted"], await channel.SendAsync(new("dm:staff-one"), "two"));
        Assert.Equal(2, http.AuthCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsInvalidOrRateLimitedRecipientsEvenWhenAReceiptIsPresent(bool invalid)
    {
        using var env = new BotEnvironment();
        var http = new RobotApi((_, _) => invalid
            ? new { processQueryKey = "reported", invalidStaffIdList = new[] { "staff-one" } }
            : new { processQueryKey = "reported", flowControlledStaffIdList = new[] { "staff-one" } });
        using var channel = Open(env, http);
        await Assert.ThrowsAsync<HttpRequestException>(() => channel.SendAsync(new("dm:staff-one"), "one"));
        Assert.Single(http.Messages);
    }

    [Fact]
    public async Task DeniedOrCancelledOperationsNeverReachTheNetwork()
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(_ => throw new InvalidOperationException());
        using var channel = Open(env, http);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("dm:Staff-one"), "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("dm:staff-one", "thread"), "x"));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.SendAsync(new("dm:staff-one"), "x", stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(new Receiver(), stop.Token));
        Assert.Empty(http.Requests);
        Assert.Throws<InvalidOperationException>(() => new DingTalkChannel(Access,
            clientIdVariable: env.BotVariable, clientSecretVariable: env.AppVariable + "_MISSING"));
    }
}
