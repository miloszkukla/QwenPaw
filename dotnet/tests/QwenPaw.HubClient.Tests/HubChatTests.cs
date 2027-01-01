using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QwenPaw.HubClient.Tests;

public sealed class HubChatTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string End = """data: {"object":"response","id":"run","status":"completed","output":[]}""";
    private const string Start = """data: {"object":"content","type":"text","msg_id":"one","text":"Hello","delta":true}""";

    private sealed record Request(HttpMethod Method, string Path, string Body);

    private sealed class Stub(Func<Request, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("127.0.0.1", uri.Host);
            if (uri.AbsolutePath == "/api/auth/login")
            {
                return Json(JsonSerializer.Serialize(new
                {
                    token = new string('A', 64), scope = "all", expires_at = DateTimeOffset.UtcNow.AddDays(1),
                    user = new { user_id = new string('a', 32), username = "fixture", disabled = false, is_admin = false }
                }));
            }
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var call = new Request(request.Method, uri.PathAndQuery, body);
            Requests.Add(call);
            return respond(call);
        }
    }

    private static async Task<HubConnection> Session(Stub handler)
    {
        var connection = new HubConnection("http://127.0.0.1:8123", handler);
        await connection.LoginAsync("fixture", "synthetic-only", Token);
        return connection;
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Sse(Stream stream, string? chat = "chat", string? run = "run")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream") { CharSet = "utf-8" };
        if (chat != null) response.Headers.Add("X-QwenPaw-Chat-Id", chat);
        if (run != null) response.Headers.Add("X-QwenPaw-Run-Id", run);
        return response;
    }

    private static HttpResponseMessage Sse(string text, string? chat = "chat", string? run = "run") =>
        Sse(new MemoryStream(Encoding.UTF8.GetBytes(text + "\n\n")), chat, run);

    [Fact]
    public async Task MemberListingsUseSelectedAgentAndPageThroughInvisibleRows()
    {
        var replies = new Queue<string>(
        [
            """{"agents":[{"id":"a&b","name":"Member","instructions":"hidden"},{"id":"disabled","enabled":false}]}""",
            """[{"id":"chat:3","name":"History","agent_id":"a&b"},{"id":"old","agent_id":"a&b","archived":true}]""",
            """
            {"messages":[
              {"object":"message","id":"a+?","role":"tool","type":"plugin_call_output","content":[{"type":"text","text":"hidden"}]},
              {"object":"message","id":"b","role":"assistant","type":"plugin_call","content":[{"type":"data","data":{"arguments":"hidden"}}]}
            ],"has_more":true,"next_before":"a+?"}
            """,
            """
            {"messages":[
              {"object":"message","id":"c","role":"user","type":"message","content":[{"type":"text","text":"Question"},{"type":"image","image_url":"hidden"}]},
              {"object":"message","id":"d","role":"assistant","type":"message","content":[{"type":"text","text":"Answer"},{"type":"data","data":{"output":"hidden"}}]},
              {"object":"message","id":"e","role":"system","type":"message","content":[{"type":"text","text":"hidden"}]}
            ],"has_more":false,"next_before":null}
            """
        ]);
        var stub = new Stub(_ => Json(replies.Dequeue()));
        using var connection = await Session(stub);
        var client = new HubChat(connection);
        var agent = Assert.Single(await client.AgentsAsync(Token));
        Assert.Equal(new ChatAgent("a&b", "Member"), agent);
        var chat = Assert.Single(await client.ListAsync(agent.Id, Token));
        Assert.Equal(new ChatItem("chat:3", "History"), chat);
        var first = await client.HistoryAsync(agent.Id, chat.Id, null, Token);
        Assert.Empty(first.Messages);
        Assert.Equal("a+?", first.Before);
        var second = await client.HistoryAsync(agent.Id, chat.Id, first.Before, Token);
        Assert.Null(second.Before);
        Assert.Collection(second.Messages,
            x => Assert.Equal(new ChatLine("c", "user", "Question"), x),
            x => Assert.Equal(new ChatLine("d", "assistant", "Answer"), x));
        Assert.All(stub.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal("/api/agents", stub.Requests[0].Path);
        Assert.Equal("/api/chats?agent_id=a%26b&archived=false", stub.Requests[1].Path);
        Assert.StartsWith("/api/chats/chat%3A3/messages?agent_id=a%26b&", stub.Requests[2].Path);
        Assert.EndsWith("&before=a%2B%3F", stub.Requests[3].Path);
    }

    [Fact]
    public async Task LostSubscriptionCanRecoverAndStopOnlyTheExactRun()
    {
        var stub = new Stub(call => Json(call.Method == HttpMethod.Get
            ? """{"status":"running","run_id":"run:7","detail":"hidden"}"""
            : """{"stopped":false}"""));
        using var connection = await Session(stub);
        var client = new HubChat(connection);
        var current = Assert.IsType<string>(await client.ActiveRunAsync("a", "chat", Token));
        Assert.Equal("run:7", current);
        Assert.False(await client.StopAsync("a", current, Token));
        Assert.Collection(stub.Requests,
            x => Assert.Equal("/api/chats/chat/status?agent_id=a", x.Path),
            x =>
            {
                Assert.Equal(HttpMethod.Post, x.Method);
                Assert.Equal("/api/runs/run%3A7/cancel?agent_id=a", x.Path);
            });
        await Assert.ThrowsAsync<HubClientException>(() => client.StopAsync("a", "../another", Token));
        Assert.Equal(2, stub.Requests.Count);
    }

    private sealed class Fragmented(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..1], ct);
    }

    [Fact]
    public async Task FragmentedUtf8AndCrLfDeliverFullReplacementLinesAndDeduplicateFinalOutput()
    {
        const string saved = """
            {"object":"message","role":"assistant","id":"one","type":"message","metadata":{"qwenpaw_transcript_position":{"turn_id":"run:7"}},"content":[{"type":"text","text":"Saved","msg_id":"one"},{"type":"data","data":{"output":"hidden"}}]}
            """;
        var wire = string.Join("\r\n\r\n",
            ": heartbeat",
            Start,
            """data: {"object":"content","type":"text","msg_id":"one","text":" 🌐","delta":true}""",
            """data: {"object":"content","type":"text","msg_id":"one","text":"Replaced","delta":false}""",
            """data: {"object":"content","type":"data","text":"hidden"}""",
            """data: {"object":"content","role":"tool","type":"text","text":"hidden"}""",
            """data: {"object":"message","type":"plugin_call_output","role":"tool","content":[{"type":"text","text":"hidden"}]}""",
            "data: " + saved,
            "data: {\"object\":\"response\",\"id\":\"run:7\",\r\ndata: \"status\":\"completed\",\"output\":[" + saved + "]}",
            "");
        var streamed = new Fragmented(wire);
        var stub = new Stub(_ => Sse(streamed, "chat%3A3", "run%3A7"));
        using var connection = await Session(stub);
        List<ChatPulse> received = [];
        string status = await new HubChat(connection).SendAsync("a", "chat:3", "Ask", pulse =>
        {
            received.Add(pulse);
            return Task.CompletedTask;
        }, Token);
        Assert.False(streamed.CanRead);
        Assert.Equal("completed", status);
        Assert.Equal(new ChatPulse("chat:3", "run:7", null), received[0]);
        Assert.Equal(["Hello", "Hello 🌐", "Replaced", "Saved"], received.Skip(1).Select(x => x.Message!.Text));
        Assert.All(received.Skip(1), x => Assert.Equal(new ChatPulse("chat:3", "run:7",
            new ChatLine("one", "assistant", x.Message!.Text)), x));
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/api/console/chat?agent_id=a", request.Path);
        var sent = JsonElement.Parse(request.Body);
        Assert.Equal("chat:3", sent.GetProperty("expected_chat_id").GetString());
        Assert.Equal("Ask", sent.GetProperty("prompt").GetString());
        Assert.False(sent.TryGetProperty("session_id", out _));
    }

    [Fact]
    public async Task FreshSessionsReceiveFinalOnlyMessagesAndNeverDecideApprovals()
    {
        var stub = new Stub(call => Sse(call.Body.Contains("first", StringComparison.Ordinal)
            ? """data: {"object":"response","status":"failed","error":"private","id":"run","output":[{"object":"message","role":"assistant","type":"message","id":"answer","content":[{"type":"text","text":"Partial reply"}]}]}"""
            : """data: {"type":"approval_required","approval":{"arguments":"private"}}"""));
        using var connection = await Session(stub);
        var client = new HubChat(connection);
        List<ChatPulse> pulses = [];
        Task Receive(ChatPulse pulse)
        {
            pulses.Add(pulse);
            return Task.CompletedTask;
        }

        Assert.Equal("failed", await client.SendAsync("a", null, "first", Receive, Token));
        Assert.Equal("waiting_for_approval", await client.SendAsync("a", null, "second", Receive, Token));
        Assert.Collection(pulses, x => Assert.Null(x.Message),
            x => Assert.Equal(new ChatLine("answer", "assistant", "Partial reply"), x.Message),
            x => Assert.Null(x.Message));
        Assert.All(stub.Requests, x => Assert.Equal("/api/console/chat?agent_id=a", x.Path));
        var sessions = stub.Requests.Select(x => JsonElement.Parse(x.Body).GetProperty("session_id").GetString()).ToArray();
        Assert.Equal(2, sessions.Distinct().Count());
        Assert.All(sessions, value => Assert.True(Guid.TryParse(value, out _)));
    }

    [Theory]
    [InlineData(null, "run", End)]
    [InlineData("chat", null, End)]
    [InlineData("wrong", "run", End)]
    [InlineData("chat", "run%2Fother", End)]
    [InlineData("chat", "other", End)]
    [InlineData("chat", "run", Start)]
    [InlineData("chat", "run", """data: {"object":"response","id":"run","id":"other","status":"completed","output":[]}""")]
    [InlineData("chat", "run", """data: {"object":"message","role":"assistant","metadata":{"qwenpaw_transcript_position":{"turn_id":"other"}}}""")]
    [InlineData("chat", "run", """data: {"object":"response","id":"run","status":"running","output":[]}""")]
    [InlineData("chat", "run", "data: {private")]
    public async Task InvalidOrTruncatedRunsFailWithoutRetryOrImplicitStop(string? chat, string? run, string wire)
    {
        var stub = new Stub(_ => Sse(wire, chat, run));
        using var connection = await Session(stub);
        var error = await Assert.ThrowsAsync<HubClientException>(() =>
            new HubChat(connection).SendAsync("a", "chat", "Ask", _ => Task.CompletedTask, Token));
        Assert.DoesNotContain("private", error.Message);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task OversizedUnterminatedLineFailsBeforeTheFollowingTerminalEvent()
    {
        var stub = new Stub(_ => Sse(":" + new string('x', 2 << 20) + "\n\n" + End));
        using var connection = await Session(stub);
        var error = await Assert.ThrowsAsync<HubClientException>(() =>
            new HubChat(connection).SendAsync("a", "chat", "Ask", _ => Task.CompletedTask, Token));
        Assert.Contains("limit", error.Message);
        Assert.Single(stub.Requests);
    }

    private sealed class Pending : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingAStreamingReadDetachesWithoutStoppingTheRun(bool disposeConnection)
    {
        var stream = new Pending();
        var stub = new Stub(_ => Sse(stream));
        using var connection = await Session(stub);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var live = new HubChat(connection).SendAsync("a", null, "Ask", _ => Task.CompletedTask, cancellation.Token);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        if (disposeConnection) connection.Dispose();
        else cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live);
        Assert.False(stream.CanRead);
        Assert.Single(stub.Requests);
    }
}
