using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace QwenPaw.Channels.Tests;

public sealed class WeChatChannelTests
{
    private static readonly ChannelAccess Access = new(["alice", "bob"], ["wechat:alice", "wechat:group:room"]);

    private sealed class EndOfPolls : Exception;

    private sealed class ILink(BotEnvironment bot) : HttpMessageHandler
    {
        public Queue<object> Polls { get; } = new();
        public Queue<object> Receipts { get; } = new();
        public List<string> Cursors { get; } = [];
        public List<JsonElement> Sent { get; } = [];
        public Action<CancellationToken>? WhenWaiting { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://ilinkai.weixin.qq.com/ilink/bot/", new Uri(request.RequestUri!, ".").AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.True(request.Headers.Authorization?.Parameter == bot.Bot);
            Assert.Equal("ilink_bot_token", Assert.Single(request.Headers.GetValues("AuthorizationType")));
            var uin = Assert.Single(request.Headers.GetValues("X-WECHAT-UIN"));
            Assert.True(uint.TryParse(Encoding.ASCII.GetString(Convert.FromBase64String(uin)), out _));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.Equal("2.0.1", body.Field("base_info").Text("channel_version"));
            Assert.False(body.GetRawText().Contains(bot.Bot, StringComparison.Ordinal));

            object response;
            if (request.RequestUri!.AbsolutePath.EndsWith("/getupdates", StringComparison.Ordinal))
            {
                Cursors.Add(body.Text("get_updates_buf")!);
                if (Polls.Count == 0)
                {
                    if (WhenWaiting == null) throw new EndOfPolls();
                    WhenWaiting(cancellationToken);
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                response = Polls.Dequeue();
            }
            else
            {
                Assert.Equal("/ilink/bot/sendmessage", request.RequestUri.AbsolutePath);
                Sent.Add(body.Field("msg"));
                response = Receipts.Dequeue();
            }
            if (response is Exception ex) throw ex;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }

    private static object Message(string? context, string sender = "alice", string group = "",
        string text = "hello", int type = 1, long id = 1, object[]? items = null) => new
    {
        from_user_id = sender,
        group_id = group,
        context_token = context,
        message_type = type,
        msg_id = id,
        item_list = items ?? [new { type = 1, text_item = new { text } }]
    };

    private static object Batch(string cursor, params object[] messages) =>
        new { ret = 0, msgs = messages, get_updates_buf = cursor };

    private static async Task DrainAsync(WeChatChannel channel, Receiver receiver) =>
        await Assert.ThrowsAsync<EndOfPolls>(() => channel.RunAsync(receiver, CancellationToken.None));

    [Fact]
    public async Task PollsWithExactAllowlistsAndRepliesWithinTheOriginalGroupContext()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        string direct = Guid.NewGuid().ToString(), group = Guid.NewGuid().ToString();
        api.Polls.Enqueue(Batch("next",
            Message("wrong-case", "Alice", "room"), Message("not-listed", "eve", "room"),
            Message("wrong-room", "alice", "Room"), Message("not-listed-direct", "bob"),
            Message("echo", type: 2), Message("media", items: [new { type = 2 }]),
            Message(direct), Message(group, "bob", "room", items:
            [
                new
                {
                    type = 1,
                    text_item = new { text = " answer " },
                    ref_msg = new { message_item = new { type = 1, text_item = new { text = "question" } } }
                },
                new { type = 3, voice_item = new { text_item = new { text = "transcript" } } }
            ])));
        api.Polls.Enqueue(new { msgs = Array.Empty<object>(), get_updates_buf = "" });
        api.Receipts.Enqueue(new { message_id = "direct-id" });
        api.Receipts.Enqueue(new { message_id = 12345678901234567890UL });
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        List<string> receipts = [];
        var receiver = new Receiver(async (message, ct) =>
        {
            receipts.Add(Assert.Single(await channel.SendAsync(message.Target, "ok", ct)));
        });

        await DrainAsync(channel, receiver);

        Assert.Equal(["", "next", "next"], api.Cursors);
        Assert.Equal(["direct-id", "12345678901234567890"], receipts);
        Assert.Collection(receiver.Received, dm =>
        {
            Assert.Equal("wechat", dm.Channel);
            Assert.Equal("alice", dm.SenderId);
            Assert.False(dm.IsGroup);
            Assert.Equal("wechat:alice", dm.SessionId);
            Assert.Equal("hello", dm.Text);
        }, room =>
        {
            Assert.True(room.IsGroup);
            Assert.Equal("bob", room.SenderId);
            Assert.Equal("wechat:group:room", room.SessionId);
            Assert.Equal("[quoted message: question]\nanswer\ntranscript", room.Text);
        });
        foreach (var message in receiver.Received)
        {
            Assert.Equal(message.SessionId, message.Target.ConversationId);
            Assert.Matches("^[0-9a-f]{64}$", message.EventId);
            Assert.True(Guid.TryParseExact(message.Target.ThreadId, "N", out _));
            string serialized = JsonSerializer.Serialize(message);
            Assert.False(serialized.Contains(direct) || serialized.Contains(group) || serialized.Contains(bot.Bot));
        }
        Assert.Collection(api.Sent, dm =>
        {
            Assert.Equal("alice", dm.Text("to_user_id"));
            Assert.True(dm.Text("context_token") == direct);
        }, room =>
        {
            Assert.Equal("bob", room.Text("to_user_id"));
            Assert.True(room.Text("context_token") == group);
            Assert.Equal("", room.Text("from_user_id"));
            Assert.Equal(2, room.Number("message_type"));
            Assert.Equal(2, room.Number("message_state"));
            var item = Assert.Single(room.Field("item_list").EnumerateArray());
            Assert.Equal(1, item.Number("type"));
            Assert.Equal("ok", item.Field("text_item").Text("text"));
        });
    }

    [Fact]
    public async Task AdmissionFailureRollsBackOnlyTheRejectedHandleAndKeepsTheOldCursor()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        var batch = Batch("after", Message("a"), Message("b", text: "two"));
        api.Polls.Enqueue(Batch("before"));
        api.Polls.Enqueue(batch);
        api.Polls.Enqueue(batch);
        api.Polls.Enqueue(Batch("last", Message("a", text: "replayed"), Message("c", text: "two")));
        var receiver = new Receiver((message, _) => message.Text == "two"
            ? throw new IOException("Host refused message.") : Task.CompletedTask);

        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(receiver, CancellationToken.None));
        var retry = new Receiver();
        await DrainAsync(channel, retry);

        Assert.Equal(["", "before", "before", "after", "last"], api.Cursors);
        var admitted = Assert.Single(retry.Received);
        Assert.Equal(receiver.Received[1].EventId, admitted.EventId);
        Assert.NotEqual(receiver.Received[1].Target, admitted.Target);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(receiver.Received[1].Target, "no"));
        api.Receipts.Enqueue(new { ret = 0 });
        api.Receipts.Enqueue(new { errcode = 0 });
        await channel.SendAsync(admitted.Target, "reply to second");
        await channel.SendAsync(receiver.Received[0].Target, "reply to first");
        Assert.Equal(["b", "a"], api.Sent.Select(m => m.Text("context_token")));
    }

    [Fact]
    public async Task HandlesAreBoundToOneAccountAndConversationAndAbsentContextDoesNotReuseAnother()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        api.Polls.Enqueue(Batch("end", Message("first"), Message("second", group: "room"),
            Message(null, text: "receive only", id: 2)));
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        using var otherBot = new BotEnvironment();
        var otherApi = new ILink(otherBot);
        using var other = new WeChatChannel(Access, otherBot.BotVariable, otherApi);
        var receiver = new Receiver();
        await DrainAsync(channel, receiver);
        Assert.Equal(3, receiver.Received.Count);
        var direct = receiver.Received[0].Target;
        var group = receiver.Received[1].Target;
        Assert.Null(receiver.Received[2].Target.ThreadId);
        foreach (var target in new[]
        {
            new ChannelTarget("wechat:alice"), direct with { ConversationId = group.ConversationId },
            group with { ConversationId = "wechat:unknown" }, group with { ThreadId = "second" }
        })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(target, "denied"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => other.SendAsync(direct, "denied"));
        Assert.Empty(api.Sent);
        Assert.Empty(otherApi.Sent);
    }

    [Fact]
    public async Task TransientAndStaleErrorsBackOffWithoutAdvancingOrAcceptingRejectedBatches()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        api.Polls.Enqueue(Batch("previous", Message("accepted")));
        api.Polls.Enqueue(new HttpRequestException("temporary"));
        api.Polls.Enqueue(new[] { 1 });
        api.Polls.Enqueue(new { ret = "0", get_updates_buf = "bad", msgs = new[] { Message("bad", text: "bad") } });
        api.Polls.Enqueue(new { ret = 0, errcode = 1 });
        api.Polls.Enqueue(new { ret = -14 });
        api.Polls.Enqueue(new { errcode = -14 });
        api.Polls.Enqueue(new { ret = -1 });
        api.Polls.Enqueue(Batch("after", Message("recovered", text: "ok")));
        List<double> pauses = [];
        using var channel = new WeChatChannel(Access, bot.BotVariable, api, delay: (interval, _) =>
        {
            pauses.Add(interval.TotalSeconds);
            return Task.CompletedTask;
        });
        var receiver = new Receiver();
        await DrainAsync(channel, receiver);
        Assert.Equal([5d, 10d, 3d, 6d, 10d, 3600d, 3600d], pauses);
        Assert.Equal(Enumerable.Repeat("previous", 8).Prepend("").Append("after"), api.Cursors);
        Assert.Equal(["hello", "ok"], receiver.Received.Select(m => m.Text));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(receiver.Received[0].Target, "old"));
    }

    [Fact]
    public async Task TextChunksPreserveSurrogatePairsAndStatusOnlyReceiptsUseClientIds()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        api.Polls.Enqueue(Batch("end", Message("context")));
        api.Receipts.Enqueue(new { errcode = 0 });
        api.Receipts.Enqueue(new { ret = 0, message_id = "server" });
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        var receiver = new Receiver();
        await DrainAsync(channel, receiver);
        var target = Assert.Single(receiver.Received).Target;
        string text = new string('a', 2999) + "🚀";
        var ids = await channel.SendAsync(target, text);
        Assert.Equal(2, api.Sent.Count);
        Assert.True(Guid.TryParse(ids[0], out _));
        Assert.Equal(api.Sent[0].Text("client_id"), ids[0]);
        Assert.NotEqual(ids[0], api.Sent[1].Text("client_id"));
        Assert.Equal("server", ids[1]);
        Assert.Equal([text[..2999], "🚀"], api.Sent.Select(m => m.Field("item_list")[0].Field("text_item").Text("text")));
    }

    [Fact]
    public async Task ExplicitErrorsOverrideIdsAndUncertainDeliveryNeverReplaysOrLeaksSecrets()
    {
        using var bot = new BotEnvironment();
        string context = Guid.NewGuid().ToString("N");
        var api = new ILink(bot);
        api.Polls.Enqueue(Batch("end", Message(context)));
        api.Receipts.Enqueue(new { message_id = "id", ret = 0, errcode = 5, errmsg = context });
        api.Receipts.Enqueue(new { message_id = "id", ret = "0", errmsg = bot.Bot });
        api.Receipts.Enqueue(new { errmsg = context });
        api.Receipts.Enqueue(new HttpRequestException(bot.Bot + context));
        api.Receipts.Enqueue(new { message_id = "id", ret = -2 });
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        var receiver = new Receiver();
        await DrainAsync(channel, receiver);
        var target = Assert.Single(receiver.Received).Target;
        foreach (var expected in new[]
        {
            typeof(InvalidOperationException), typeof(InvalidOperationException), typeof(InvalidDataException),
            typeof(HttpRequestException), typeof(InvalidOperationException), typeof(UnauthorizedAccessException)
        })
        {
            var error = await Assert.ThrowsAsync(expected, () => channel.SendAsync(target, "reply"));
            Assert.False(error.ToString().Contains(bot.Bot) || error.ToString().Contains(context));
        }
        Assert.Equal(5, api.Sent.Count);
    }

    [Fact]
    public async Task CancellationInterruptsLongPollAndPreventsNewRequests()
    {
        using var bot = new BotEnvironment();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var api = new ILink(bot) { WhenWaiting = _ => stop.Cancel() };
        using var channel = new WeChatChannel(Access, bot.BotVariable, api);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            channel.SendAsync(new ChannelTarget("wechat:alice"), "stop", stop.Token));
        Assert.Single(api.Cursors);
        Assert.Empty(api.Sent);
        Assert.Empty(receiver.Received);
    }

    [Fact]
    public void MissingCredentialFailsBeforePolling() =>
        Assert.Throws<InvalidOperationException>(() =>
            new WeChatChannel(Access, $"QWENPAW_TEST_MISSING_{Guid.NewGuid():N}"));

    private sealed class ManualClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public async Task RepeatedTextExpiresAfterThirtySecondsAndOldReplyHandlesAreEvicted()
    {
        using var bot = new BotEnvironment();
        var api = new ILink(bot);
        var clock = new ManualClock();
        using var channel = new WeChatChannel(Access, bot.BotVariable, api, clock);
        var receiver = new Receiver();
        foreach (var second in new[] { 0, 29, 30 })
        {
            clock.Seconds = second;
            api.Polls.Enqueue(Batch("next", Message($"message-{second}")));
            await DrainAsync(channel, receiver);
        }
        Assert.Equal(2, receiver.Received.Count);

        api.Polls.Enqueue(Batch("end", Enumerable.Range(1, 1999)
            .Select(i => Message($"context-{i}", text: $"hello-{i}")).ToArray()));
        await DrainAsync(channel, receiver);
        Assert.Equal(2001, receiver.Received.Count);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            channel.SendAsync(receiver.Received[0].Target, "evicted"));
        api.Receipts.Enqueue(new { message_id = "ok" });
        await channel.SendAsync(receiver.Received[1].Target, "still valid");
        Assert.Equal("message-30", Assert.Single(api.Sent).Text("context_token"));
    }
}
