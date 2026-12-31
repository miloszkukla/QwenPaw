using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.Channels.Tests;

public sealed class XiaoYiChannelTests
{
    private static readonly ChannelAccess Access = new(["A", "B", "sender"], ["A", "B", "conversation"]);

    [Fact]
    public void RequiresSecureGatewayAndEnvironmentCredentials()
    {
        using var keys = new BotEnvironment();
        foreach (var url in new[] { "ws://localhost/ws", "wss://user@host/ws", "wss://host/ws?key=x" })
            Assert.Throws<ArgumentException>(() => new XiaoYiChannel(Access, endpoint: new Uri(url)));

        Assert.Throws<InvalidOperationException>(() =>
            new XiaoYiChannel(Access, keys.BotVariable, "UNSET_" + Guid.NewGuid().ToString("N"), keys.AppVariable));
    }

    [Fact]
    public async Task SignsHandshakeInitializesAndKeepsWorkingUntilShutdown()
    {
        using var bot = new Bot(TimeSpan.FromMilliseconds(40));
        var run = bot.Start();
        var init = await bot.SentAsync();
        Assert.Equal("xiaoyi", bot.Channel.Name);
        Assert.True(bot.Channel.IsConnected);
        Assert.Equal(new Uri("wss://hag.cloud.huawei.com/openclaw/v1/ws/link"), bot.Endpoint);
        Assert.Equal(bot.Keys.Bot, bot.Headers["x-access-key"]);
        Assert.Equal(bot.Agent, bot.Headers["x-agent-id"]);
        string timestamp = bot.Headers["x-ts"];
        Assert.Equal(13, timestamp.Length);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(bot.Keys.App));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(timestamp)));
        Assert.Equal(signature, bot.Headers["x-sign"]);
        Assert.DoesNotContain(bot.Keys.App, bot.Headers.Values);
        Assert.Equal("clawd_bot_init", init.Text("msgType"));
        Assert.Equal(bot.Agent, Detail(init).Text("agentId"));
        Assert.Equal(Environment.MachineName, Detail(init).Text("hostname"));

        bot.Request("A", 10, 20, "message");
        await bot.NextAsync();
        // A heartbeat can precede admission on a busy test machine.
        while ((await bot.SentAsync()).Text("msgType") == "heartbeat") { }
        var heartbeat = await bot.SentAsync();
        Assert.Equal("heartbeat", heartbeat.Text("msgType"));
        Assert.True(Detail(heartbeat).GetProperty("timestamp").GetInt64() >= long.Parse(timestamp));
        var working = await bot.SentAsync();
        Assert.Equal("working", Result(working, "A", 10, 20).Field("status").Text("state"));
        await bot.StopAsync(run);
        Assert.True(bot.Peer.Disposed);
        Assert.False(bot.Channel.IsConnected);
    }

    [Fact]
    public async Task FiltersAndDeduplicatesThenAwaitsChunkedReplyInsideHandler()
    {
        using var bot = new Bot();
        var answer = new string('x', 3999) + "😃";
        var receipt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Receiver(async (message, ct) =>
        {
            var ids = await bot.Channel.SendAsync(message.Target, answer, ct);
            receipt.SetResult(Assert.Single(ids));
        });
        var run = bot.Start(handler);
        await bot.SentAsync();
        foreach (string session in new[] { "sender", "conversation", "a", "", "A " })
            bot.Request(session, 1, 2, "wrong");
        bot.Request("A", 3, 4, "wrong", "another-agent");
        bot.Peer.Push(new { method = "tasks/cancel", sessionId = "sender", id = 5 });
        bot.Peer.Push(new { method = "message/stream", id = 6, @params = new { sessionId = "A" } });
        bot.Request("A", 10, 20, "one");
        bot.Request("A", 11, 21, "one");
        bot.Peer.Push(new { method = "tasks/cancel", sessionId = "A", id = 12 });
        var first = Result(await bot.SentAsync(), "A", 10, 20);
        Assert.Equal("working", first.Field("status").Text("state"));
        var left = Result(await bot.SentAsync(), "A", 10, 20);
        var right = Result(await bot.SentAsync(), "A", 10, 20);
        Assert.Equal("artifact-update", left.Text("kind"));
        Assert.False(left.GetProperty("lastChunk").GetBoolean());
        Assert.True(right.GetProperty("lastChunk").GetBoolean());
        Assert.True(right.GetProperty("append").GetBoolean());
        Assert.False(right.GetProperty("final").GetBoolean());
        Assert.Equal(answer, ArtifactText(left) + ArtifactText(right));
        string id = await receipt.Task.WaitAsync(bot.Token);
        Assert.StartsWith("artifact_", id);
        Assert.Equal(id, left.Field("artifact").Text("artifactId"));
        Assert.Equal(id, right.Field("artifact").Text("artifactId"));
        await bot.TerminalAsync("A", 10, 20, "completed");
        Assert.Equal(12, Result(await bot.SentAsync(), "A", 12, 12).GetProperty("id").GetInt32());
        await bot.StopAsync(run);
        var message = Assert.Single(handler.Received);
        Assert.Equal("A", message.SenderId);
        Assert.Equal("A", message.Target.ConversationId);
        Assert.Equal("xiaoyi:A", message.SessionId);
        Assert.StartsWith("xiaoyi:event:", message.EventId);
        Assert.False(message.IsGroup);
        Assert.Equal("hello world", message.Text);
    }

    [Fact]
    public async Task RepliesStayBoundToTheirTaskAndCannotBeReplayedOrRedirected()
    {
        using var bot = new Bot();
        var run = bot.Start();
        await bot.SentAsync();
        bot.Request("A", "r1", "t1", "first");
        bot.Request("A", "r2", "t2", "second");
        var first = await bot.NextAsync();
        var second = await bot.NextAsync();
        Assert.NotEqual(first, second);
        await bot.SentAsync();
        await bot.SentAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.Channel.SendAsync(new("A"), "bare"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            bot.Channel.SendAsync(first with { ConversationId = "sender" }, "denied"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bot.Channel.SendAsync(first with { ConversationId = "B" }, "changed"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bot.Channel.SendAsync(second, "aborted", new CancellationToken(true)));

        await bot.Channel.SendAsync(second, "second reply", bot.Token);
        Assert.Equal("second reply", ArtifactText(Result(await bot.SentAsync(), "A", "r2", "t2")));
        await bot.TerminalAsync("A", "r2", "t2", "completed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.Channel.SendAsync(second, "again"));
        await bot.Channel.FinishAsync(first, XiaoYiOutcome.Failed, bot.Token);
        await bot.TerminalAsync("A", "r1", "t1", "failed");
        await bot.StopAsync(run);
    }

    [Fact]
    public async Task CancelAcknowledgesAndClearRevokesOnlyTheMatchingSession()
    {
        using var bot = new Bot();
        var run = bot.Start();
        await bot.SentAsync();
        bot.Request("A", 10, 20, "same");
        bot.Request("B", 11, 21, "same");
        var a = await bot.NextAsync();
        var b = await bot.NextAsync();
        await bot.SentAsync();
        await bot.SentAsync();
        bot.Peer.Push(new { action = "tasks/cancel", sessionId = "B", id = 40 });
        bot.Peer.Push(new { method = "clearContext", @params = new { sessionId = "A" }, id = 50 });
        var cancel = Result(await bot.SentAsync(), "B", 40, 40);
        Assert.Equal("canceled", cancel.Field("status").Text("state"));
        Assert.Equal(40, cancel.GetProperty("id").GetInt32());
        var clear = Result(await bot.SentAsync(), "A", 50, 50);
        Assert.Equal("cleared", clear.Field("status").Text("state"));
        Assert.False(clear.TryGetProperty("id", out _));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.Channel.SendAsync(a, "stale"));
        await bot.Channel.FinishAsync(b, XiaoYiOutcome.Canceled, bot.Token);
        await bot.TerminalAsync("B", 11, 21, "canceled");
        await bot.StopAsync(run);
    }

    [Fact]
    public async Task AmbiguousWriteConsumesTargetWithoutRetry()
    {
        using var bot = new Bot();
        var run = bot.Start();
        await bot.SentAsync();
        bot.Request("A", "r", "t", "m");
        var target = await bot.NextAsync();
        await bot.SentAsync();
        bot.Peer.FailNextWrite = true;
        await Assert.ThrowsAsync<IOException>(() => bot.Channel.SendAsync(target, "only once"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.Channel.SendAsync(target, "duplicate"));
        await bot.StopAsync(run);
    }

    [Fact]
    public async Task ReconnectInvalidatesOldTasksAndKeepsTheDuplicateWindow()
    {
        using var replacement = new Peer();
        using var bot = new Bot(next: replacement);
        var run = bot.Start();
        await bot.SentAsync();
        bot.Request("A", "r", "t", "original");
        var target = await bot.NextAsync();
        await bot.SentAsync();
        bot.Peer.Close();

        var init = await replacement.SentAsync(bot.Token);
        Assert.Equal("clawd_bot_init", init.Text("msgType"));
        Assert.True(bot.Peer.Disposed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.Channel.SendAsync(target, "stale"));
        foreach (var id in new[] { "original", "new" })
        {
            replacement.Push(new
            {
                method = "message/stream",
                id,
                @params = new
                {
                    sessionId = "A",
                    message = new { messageId = id, parts = new[] { new { kind = "text", text = id } } }
                }
            });
        }
        var fresh = await bot.NextAsync();
        Assert.NotEqual(target, fresh);
        var working = Result(await replacement.SentAsync(bot.Token), "A", "new", "new");
        Assert.Equal("working", working.Field("status").Text("state"));
        await bot.StopAsync(run);
    }

    private static JsonElement Detail(JsonElement envelope) =>
        JsonSerializer.Deserialize<JsonElement>(envelope.GetProperty("msgDetail").GetString()!);

    private static JsonElement Result(JsonElement envelope, string session, object request, object task)
    {
        Assert.Equal("agent_response", envelope.Text("msgType"));
        Assert.Equal(session, envelope.Text("sessionId"));
        Assert.Equal(JsonSerializer.Serialize(task), envelope.GetProperty("taskId").GetRawText());
        var detail = Detail(envelope);
        Assert.Equal("2.0", detail.Text("jsonrpc"));
        Assert.Equal(JsonSerializer.Serialize(request), detail.GetProperty("id").GetRawText());
        return detail.GetProperty("result");
    }

    private static string ArtifactText(JsonElement result) =>
        result.GetProperty("artifact").GetProperty("parts")[0].GetProperty("text").GetString()!;

    private sealed class Bot : IDisposable
    {
        private readonly BotEnvironment _agent = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(8));
        private readonly Channel<ChannelTarget> _targets = System.Threading.Channels.Channel.CreateUnbounded<ChannelTarget>();

        internal BotEnvironment Keys { get; } = new();
        internal string Agent => _agent.Bot;
        internal CancellationToken Token => _stop.Token;
        internal Peer Peer { get; } = new();
        internal XiaoYiChannel Channel { get; }
        internal Uri? Endpoint { get; private set; }
        internal IReadOnlyDictionary<string, string> Headers { get; private set; } = null!;

        internal Bot(TimeSpan? heartbeat = null, Peer? next = null)
        {
            Channel = new XiaoYiChannel(Access, Keys.BotVariable, Keys.AppVariable, _agent.BotVariable, null,
                (endpoint, headers, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Endpoint = endpoint;
                    Headers = headers;
                    return Task.FromResult<WebSocket>(Peer.Disposed && next != null ? next : Peer);
                }, heartbeat ?? TimeSpan.FromMinutes(1));
        }

        internal Task Start(Receiver? handler = null) =>
            Channel.RunAsync(handler ?? new Receiver((message, ct) =>
                _targets.Writer.WriteAsync(message.Target, ct).AsTask()), Token);

        internal async Task StopAsync(Task run)
        {
            await _stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        internal ValueTask<ChannelTarget> NextAsync() => _targets.Reader.ReadAsync(Token);

        internal async Task<JsonElement> SentAsync()
        {
            var frame = await Peer.SentAsync(Token);
            Assert.Equal(Agent, frame.Text("agentId"));
            return frame;
        }

        internal void Request(string session, object request, object task, string messageId, string? agent = null)
        {
            Peer.Push(new
            {
                agentId = agent ?? Agent,
                id = request,
                method = "message/stream",
                @params = new
                {
                    sessionId = session,
                    id = task,
                    message = new
                    {
                        messageId,
                        parts = new[]
                        {
                            new { kind = "text", text = "hello" },
                            new { kind = "data", text = "ignored" },
                            new { kind = "text", text = "world" }
                        }
                    }
                }
            });
        }

        internal async Task TerminalAsync(string session, object request, object task, string expectedState)
        {
            var status = Result(await SentAsync(), session, request, task);
            Assert.Equal("status-update", status.Text("kind"));
            Assert.False(status.GetProperty("final").GetBoolean());
            Assert.Equal(expectedState, status.Field("status").Text("state"));
            var message = status.Field("status").Field("message");
            Assert.Equal("agent", message.Text("role"));
            Assert.Equal(expectedState == "completed" ? "Done" : "", message.GetProperty("parts")[0].Text("text"));
            var final = Result(await SentAsync(), session, request, task);
            Assert.Equal("artifact-update", final.Text("kind"));
            Assert.True(final.GetProperty("final").GetBoolean());
            Assert.True(final.GetProperty("lastChunk").GetBoolean());
            Assert.Equal("", ArtifactText(final));
        }

        public void Dispose()
        {
            Channel.Dispose();
            Keys.Dispose();
            _agent.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class Peer : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<JsonElement> _outgoing = Channel.CreateUnbounded<JsonElement>();
        private ReadOnlyMemory<byte> _frame;
        internal bool Disposed { get; private set; }

        internal void Push(object frame) => _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(frame));
        internal bool FailNextWrite { get; set; }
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
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("Simulated interruption.");
            }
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
