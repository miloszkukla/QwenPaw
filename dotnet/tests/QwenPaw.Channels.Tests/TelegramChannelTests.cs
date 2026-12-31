namespace QwenPaw.Channels.Tests;

public sealed class TelegramChannelTests
{
    private static readonly ChannelAccess Access = new(["42"], ["-1001", "42"]);
    private static readonly object Identity = new { ok = true, result = new { id = 999, username = "QwenBot" } };

    private static object Update(long id, long sender = 42, long chat = -1001, string chatType = "supergroup",
        bool topic = false, int? thread = null, bool bot = false, string text = "hello", object[]? entities = null) =>
        new
        {
            update_id = id,
            message = new
            {
                @from = new { id = sender, is_bot = bot },
                chat = new { id = chat, type = chatType },
                is_topic_message = topic,
                message_thread_id = thread,
                text,
                entities
            }
        };

    [Fact]
    public async Task PollFiltersByBothListsAndRoutesOnlyForumTopics()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        int poll = 0;
        var http = new FakeHttp(request =>
        {
            Assert.Null(request.Authorization);
            string endpoint = $"https://api.telegram.org/bot{env.Bot}/";
            if (request.Url.AbsoluteUri == endpoint + "getMe")
                return Identity;
            Assert.Equal(endpoint + "getUpdates", request.Url.AbsoluteUri);
            Assert.Equal(30, request.Body.GetProperty("timeout").GetInt32());
            if (++poll == 1)
            {
                Assert.False(request.Body.TryGetProperty("offset", out _));
                return new
                {
                    ok = true,
                    result = new[]
                    {
                        Update(1, sender: 41), Update(2, chat: -1002), Update(3, bot: true),
                        Update(4, chat: 42, chatType: "private"), Update(5, thread: 82),
                        Update(6, topic: true, thread: 1), Update(7, topic: true, thread: 82),
                        Update(7, topic: true, thread: 82), Update(8, text: " ")
                    }
                };
            }
            Assert.Equal(9, request.Body.GetProperty("offset").GetInt64());
            stop.Cancel();
            return new { ok = true, result = Array.Empty<object>() };
        });
        using var channel = new TelegramChannel(Access, false, env.BotVariable, http);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(2, poll);
        Assert.Equal(["telegram:42", "telegram:-1001", "telegram:-1001", "telegram:-1001:82"],
            receiver.Received.Select(m => m.SessionId));
        Assert.False(receiver.Received[0].IsGroup);
        Assert.Null(receiver.Received[1].Target.ThreadId);
        Assert.Null(receiver.Received[2].Target.ThreadId);
        Assert.Equal(new IncomingMessage("telegram", "update:7", "42", "telegram:-1001:82",
            new("-1001", "82"), "hello", true), receiver.Received[3]);
    }

    [Fact]
    public async Task MentionGateHandlesUtf16CommandsAndIgnoresOtherBots()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        object command = new { type = "bot_command", offset = 0, length = 13 };
        var http = new FakeHttp(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("getMe"))
                return Identity;
            if (request.Body.TryGetProperty("offset", out _))
                stop.Cancel();
            return new
            {
                ok = true,
                result = new[]
                {
                    Update(1), Update(2, text: "/help@ElseBot", entities: [command]),
                    Update(3, text: "/help@QwenBot", entities: [command]),
                    Update(4, text: "🙂 @QwenBot", entities: [new { type = "mention", offset = 3, length = 8 }]),
                    Update(5, chat: 42, chatType: "private")
                }
            };
        });
        using var channel = new TelegramChannel(Access, true, env.BotVariable, http);
        var receiver = new Receiver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["/help", "🙂", "hello"], receiver.Received.Select(m => m.Text));
    }

    [Fact]
    public async Task FailedHostHandoffLeavesUpdateUnconfirmedOnRestart()
    {
        using var env = new BotEnvironment();
        using var stop = new CancellationTokenSource();
        int polls = 0;
        var http = new FakeHttp(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("getMe"))
                return Identity;
            if (++polls == 2)
                Assert.Equal(12, request.Body.GetProperty("offset").GetInt64());
            return new { ok = true, result = new[] { Update(11), Update(12) } };
        });
        using var channel = new TelegramChannel(Access, false, env.BotVariable, http);
        var receiver = new Receiver((message, _) =>
        {
            if (message.EventId == "update:12" && polls == 1)
                throw new IOException("Host queue unavailable");
            if (polls == 2)
                stop.Cancel();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<IOException>(() => channel.RunAsync(receiver, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(receiver, stop.Token));
        Assert.Equal(["update:11", "update:12", "update:12"], receiver.Received.Select(m => m.EventId));
    }

    [Fact]
    public async Task SendRoutesChunksInOrderWithoutSplittingSurrogatePairs()
    {
        using var env = new BotEnvironment();
        int id = 50;
        var http = new FakeHttp(request =>
        {
            Assert.Equal($"https://api.telegram.org/bot{env.Bot}/sendMessage", request.Url.AbsoluteUri);
            Assert.Equal(-1001, request.Body.GetProperty("chat_id").GetInt64());
            Assert.Equal(82, request.Body.GetProperty("message_thread_id").GetInt64());
            return new { ok = true, result = new { message_id = ++id } };
        });
        using var channel = new TelegramChannel(Access, false, env.BotVariable, http);
        string text = new string('a', 3999) + "🙂b";
        var receipts = await channel.SendAsync(new("-1001", "82"), text);
        Assert.Equal(["51", "52"], receipts);
        Assert.Equal(text, string.Concat(http.Requests.Select(r => r.Body.GetProperty("text").GetString())));
    }

    [Fact]
    public async Task SendEnforcesImmutablePolicyAndRejectsBadTargetsBeforeTransport()
    {
        using var env = new BotEnvironment();
        var destinations = new List<string> { "42" };
        var access = new ChannelAccess([], destinations);
        destinations.Add("7");
        var http = new FakeHttp(_ => throw new InvalidOperationException());
        using var channel = new TelegramChannel(access, false, env.BotVariable, http);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(new("7"), "hello"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("42", "-7"), "hello"));
        await Assert.ThrowsAsync<ArgumentException>(() => channel.SendAsync(new("42"), " "));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.SendAsync(new("42"), "x", stop.Token));
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApiAndTransportErrorsDoNotExposeTokensOrRetry(bool transport)
    {
        using var env = new BotEnvironment();
        var http = new FakeHttp(request => transport
            ? throw new HttpRequestException(request.Url.AbsoluteUri)
            : new { ok = false, description = env.Bot });
        using var channel = new TelegramChannel(Access, false, env.BotVariable, http);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => channel.SendAsync(new("42"), "x"));
        Assert.DoesNotContain(env.Bot, error.ToString());
        Assert.Single(http.Requests);
    }

    [Fact]
    public void MissingCredentialFailsAtConstruction()
    {
        string missing = $"QWENPAW_TEST_MISSING_{Guid.NewGuid():N}";
        Assert.Throws<InvalidOperationException>(() => new TelegramChannel(Access, botTokenVariable: missing));
    }
}
