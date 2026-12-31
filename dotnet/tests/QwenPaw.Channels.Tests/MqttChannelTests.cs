using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.Channels.Tests;

public sealed class MqttChannelTests
{
    private static readonly Uri Broker = new("mqtts://test.invalid");
    private static readonly ChannelAccess Access = new(["A", "B", "sender"], ["A", "B", "conversation"]);
    private static MqttChannel Channel(int qos = 2, bool allowRedirect = false, bool clean = true) =>
        new(Access, Broker, "request/+/text", "reply/{client_id}", qos, cleanSession: clean,
            allowRedirect: allowRedirect);

    private static async Task StopAsync(Task run, CancellationTokenSource stop, MqttBroker broker)
    {
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(broker.Closed);
        Assert.Empty(await broker.ExpectAsync(0xe0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CallbackCanAwaitReplyBeforeInboundAcknowledgement(int qos)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel(qos);
        var broker = new MqttBroker();
        string answer = "answer " + new string('界', 64);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new Receiver(async (message, token) =>
            result.TrySetResult(Assert.Single(await channel.SendAsync(message.Target, answer, token))));
        var run = channel.RunStreamAsync(broker, receiver, stop.Token);
        var connect = await broker.SubscribeAsync(qos);
        Assert.Equal(2, connect[7]);
        broker.Deliver("request/A/text", "  hello  ", qos, 7);
        var body = await broker.ExpectAsync((byte)(0x30 | qos << 1));
        Assert.Equal(new byte[] { 0, 7 }, body[..2]);
        Assert.Equal("reply/A", Encoding.UTF8.GetString(body[2..9]));
        Assert.Equal(answer, Encoding.UTF8.GetString(body[(qos == 0 ? 9 : 11)..]));
        if (qos != 0)
        {
            Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(9)));
            Assert.False(result.Task.IsCompleted);
            broker.Feed(0x40, 2, 0, 99); // Unrelated receipt.
            if (qos == 1) broker.Feed(0x40, 2, 0, 2);
            else
            {
                broker.Feed(0x50, 2, 0, 2);
                Assert.Equal(new byte[] { 0, 2 }, await broker.ExpectAsync(0x62));
                Assert.False(result.Task.IsCompleted);
                broker.Feed(0x70, 2, 0, 2);
            }
            Assert.Equal(new byte[] { 0, 7 }, await broker.ExpectAsync(qos == 1 ? (byte)0x40 : (byte)0x50));
        }
        Assert.Equal("2", await result.Task.WaitAsync(stop.Token));
        if (qos == 2)
        {
            broker.Deliver("request/A/text", "hello", 2, 7, duplicate: true);
            Assert.Equal(new byte[] { 0, 7 }, await broker.ExpectAsync(0x50));
            broker.Feed(0x62, 2, 0, 7);
            Assert.Equal(new byte[] { 0, 7 }, await broker.ExpectAsync(0x70));
        }
        var message = Assert.Single(receiver.Received);
        Assert.Equal(("mqtt", "A", "mqtt:A", "hello", false),
            (message.Channel, message.SenderId, message.SessionId, message.Text, message.IsGroup));
        Assert.Equal(new ChannelTarget("A"), message.Target);
        await StopAsync(run, stop, broker);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TopicIdentityAndBothAllowlistsAreRequiredEvenWithRedirects(bool redirect)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel(allowRedirect: redirect);
        var broker = new MqttBroker();
        var receiver = new Receiver();
        var run = channel.RunStreamAsync(broker, receiver, stop.Token);
        await broker.SubscribeAsync(2);
        foreach (var topic in new[] { "other/A/text", "request/a/text", "request//text", "request/A/text/x",
            "request/sender/text", "request/conversation/text", "request/+/text" })
            broker.Deliver(topic, """{"text":"invalid","redirect_client_id":"A"}""");
        foreach (string value in new[] { "[]", "123", """{"text":12}""", """{"text":" "}""",
            """{"text":"invalid","redirect_client_id":"sender"}""",
            """{"text":"invalid","redirect_client_id":"conversation"}""",
            """{"text":"invalid","redirect_client_id":"A/other"}""" })
            broker.Deliver("request/A/text", value);
        broker.Deliver("request/A/text", new byte[] { 0xff });
        broker.Deliver("request/A/text", """{"text":"redirected","redirect_client_id":"B"}""");
        broker.Deliver("request/A/text", """{"text":"你好"}""");
        broker.Deliver("request/A/text", "你好", 1, 42);
        Assert.Equal(new byte[] { 0, 42 }, await broker.ExpectAsync(0x40));
        await StopAsync(run, stop, broker);

        var messages = receiver.Received;
        Assert.All(messages, m => Assert.Equal(("A", "mqtt:A"), (m.SenderId, m.SessionId)));
        if (redirect)
        {
            Assert.Equal("redirected", messages[0].Text);
            Assert.Equal(new ChannelTarget("B"), messages[0].Target);
        }
        Assert.Equal(new[] { "你好", "你好" }, messages.Skip(redirect ? 1 : 0).Select(m => m.Text));
        Assert.NotEqual(messages[^1].EventId, messages[^2].EventId);
    }

    [Fact]
    public async Task EnvironmentCredentialsAndClientIdentitySurviveNewStreamWithoutReplayingLostPublish()
    {
        using var env = new BotEnvironment();
        using var channel = new MqttChannel(Access, Broker, "request/+/text", "reply/{client_id}", 1,
            env.BotVariable, env.AppVariable, cleanSession: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new MqttBroker();
        var run = channel.RunStreamAsync(first, new Receiver(), stop.Token);
        var connect = await first.SubscribeAsync(1);
        Assert.Equal(192, connect[7]);
        int start = 12 + BinaryPrimitives.ReadUInt16BigEndian(connect.AsSpan(10));
        Assert.Equal(env.Bot, Encoding.UTF8.GetString(connect, start + 2, env.Bot.Length));
        Assert.Equal(env.App, Encoding.UTF8.GetString(connect[(start + env.Bot.Length + 4)..]));
        first.Deliver("request/A/text", "ready", 1, 4);
        await first.ExpectAsync(0x40);
        var publish = channel.SendAsync(new("A"), "unknown", stop.Token);
        await first.ExpectAsync(0x32);
        first.Disconnect();
        await Assert.ThrowsAsync<EndOfStreamException>(() => run);
        await Assert.ThrowsAsync<IOException>(() => publish);

        var next = new MqttBroker();
        var restarted = channel.RunStreamAsync(next, new Receiver(), stop.Token);
        Assert.Equal(connect, await next.SubscribeAsync(1, id: 3, resume: true));
        next.Deliver("request/A/text", "barrier", 1, 9);
        Assert.Equal(new byte[] { 0, 9 }, await next.ExpectAsync(0x40));
        await StopAsync(restarted, stop, next);
    }

    [Fact]
    public async Task HandlerFailureDoesNotAcknowledgeAndSubscriptionRejectionDoesNotStartCallbacks()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel();
        var receiver = new Receiver((_, _) => throw new InvalidOperationException("handler"));
        var denied = new MqttBroker();
        var failed = channel.RunStreamAsync(denied, receiver, stop.Token);
        await denied.SubscribeAsync(2, result: 128);
        await Assert.ThrowsAsync<InvalidDataException>(() => failed);
        Assert.Empty(receiver.Received);

        var broker = new MqttBroker();
        var run = channel.RunStreamAsync(broker, receiver, stop.Token);
        await broker.SubscribeAsync(2, id: 2);
        broker.Deliver("request/A/text", "message", 2);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal("handler", error.Message);
        Assert.True(broker.Closed);
        Assert.False(broker.HasOutput);
    }

    [Fact]
    public async Task ConcurrentReceiverAndMissingConfirmationAreRejected()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel();
        var broker = new MqttBroker();
        var run = channel.RunStreamAsync(broker, new Receiver(), stop.Token);
        await broker.SubscribeAsync(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            channel.RunStreamAsync(Stream.Null, new Receiver(), stop.Token));
        broker.Deliver("request/A/text", "ready", 1);
        await broker.ExpectAsync(0x40);
        var publish = channel.SendAsync(new("A"), "pending", stop.Token);
        await broker.ExpectAsync(0x34);
        broker.Feed(0x70, 2, 0, 2); // PUBCOMP cannot acknowledge a publish without PUBREC/PUBREL.
        await Assert.ThrowsAsync<InvalidDataException>(() => run);
        await Assert.ThrowsAsync<IOException>(() => publish);
    }

    [Fact]
    public async Task CancellingAWaitingPublishDisconnectsWithoutReplaying()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        using var channel = Channel();
        var broker = new MqttBroker();
        var run = channel.RunStreamAsync(broker, new Receiver(), stop.Token);
        await broker.SubscribeAsync(2);
        broker.Deliver("request/A/text", "ready", 1);
        await broker.ExpectAsync(0x40);
        var publish = channel.SendAsync(new("A"), "pending", cancel.Token);
        await broker.ExpectAsync(0x34);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(await broker.ExpectAsync(0xe0));
        Assert.False(broker.HasOutput);
        Assert.True(broker.Closed);
    }

    [Fact]
    public async Task OversizedRemainingLengthIsRejectedBeforeReadingTheBody()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel();
        var broker = new MqttBroker();
        var run = channel.RunStreamAsync(broker, new Receiver(), stop.Token);
        await broker.SubscribeAsync(2);
        broker.Feed(0x30, 0x81, 0x80, 0x40); // 1 MiB + 1
        await Assert.ThrowsAsync<InvalidDataException>(() => run);
        Assert.True(broker.Closed);
    }

    [Fact]
    public async Task DurableSessionRemembersAcceptedQosTwoDeliveryUntilRelease()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var channel = Channel(clean: false);
        var receiver = new Receiver();
        var broker = new MqttBroker();
        var run = channel.RunStreamAsync(broker, receiver, stop.Token);
        await broker.SubscribeAsync(2);
        broker.Deliver("request/A/text", "one", 2, 11);
        await broker.ExpectAsync(0x50);
        broker.Disconnect();
        await Assert.ThrowsAsync<EndOfStreamException>(() => run);
        var next = new MqttBroker();
        var resumed = channel.RunStreamAsync(next, receiver, stop.Token);
        await next.SubscribeAsync(2, id: 2, resume: true);
        next.Deliver("request/A/text", "one", 2, 11, duplicate: true);
        Assert.Equal(new byte[] { 0, 11 }, await next.ExpectAsync(0x50));
        next.Feed(0x62, 2, 0, 11);
        Assert.Equal(new byte[] { 0, 11 }, await next.ExpectAsync(0x70));
        next.Deliver("request/A/text", "two", 2, 11);
        Assert.Equal(new byte[] { 0, 11 }, await next.ExpectAsync(0x50));
        await StopAsync(resumed, stop, next);
        Assert.Equal(new[] { "one", "two" }, receiver.Received.Select(m => m.Text));
    }

    [Fact]
    public async Task InvalidRoutesCredentialsAndTransportAreRejectedWithoutConnecting()
    {
        static MqttChannel Build(string url = "mqtts://test.invalid", string filter = "request/+/text",
            string publish = "reply/{client_id}") => new(Access, new Uri(url), filter, publish);
        foreach (string url in new[] { "mqtt://test.invalid", "mqtts://user@test.invalid", "mqtts://test.invalid/path",
            "mqtts://test.invalid?a=b", "https://test.invalid" })
            Assert.Throws<ArgumentException>(() => Build(url));
        foreach (string filter in new[] { "request/x+/text", "request/#/text", "request/A/#bad" })
            Assert.Throws<ArgumentException>(() => Build(filter: filter));
        foreach (string publish in new[] { "reply/#", "reply/+", "reply/{client_id}/+", "reply/{client_id}/{}",
            "reply/{client_id}/{client_id}", "reply/static" })
            Assert.Throws<ArgumentException>(() => Build(publish: publish));
        Assert.Throws<ArgumentException>(() => new MqttChannel(Access, Broker, "x", "y/{client_id}",
            usernameVariable: "MISSING"));
        Assert.Throws<InvalidOperationException>(() => new MqttChannel(Access, Broker, "x", "y/{client_id}",
            usernameVariable: Guid.NewGuid().ToString("N"), passwordVariable: Guid.NewGuid().ToString("N")));
        using var channel = new MqttChannel(new ChannelAccess([], ["A", "A/b", "#", "A+", ".."]),
            new Uri("mqtt://127.0.0.1"), "request/#", "reply/{client_id}");
        foreach (string id in new[] { "A/b", "#", "A+", ".." })
            await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new(id), "message"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("a"), "message"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("A", "thread"), "message"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.SendAsync(new("A"), "message"));
        using var self = Build(filter: "reply/#");
        await Assert.ThrowsAsync<ArgumentException>(() => self.SendAsync(new("A"), "message"));
    }
}
