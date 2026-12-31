using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Hub.Tests;

public sealed class LoopbackInferenceTests
{
    [Theory]
    [InlineData("http://localhost:9000/v1")]
    [InlineData("http://127.0.0.2:9000/v1")]
    [InlineData("https://127.0.0.1:8000/v1")]
    [InlineData("http://127.0.0.1/v1")]
    [InlineData("http://127.0.0.1:8000/v1/../v1")]
    [InlineData("http://127.0.0.1:8000/v1?destination=other")]
    [InlineData("http://127.0.0.1:8000/v1#other")]
    [InlineData("http://local@127.0.0.1:8000/v1")]
    [InlineData("http://2130706433:8000/v1")]
    [InlineData("http://127.0.0.1:8000/admin")]
    public void DestinationRequiresCanonicalLiteralLoopback(string address)
    {
        Assert.Throws<ArgumentException>(() => LocalHubRuntime.WithInference(new Uri(address), "model"));
    }

    private sealed class Reply(string data, bool sse) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://127.0.0.1:7777/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsByteArrayAsync(token));
            Assert.Equal("tiny", body.GetProperty("model").GetString());
            Assert.Equal(64, body.GetProperty("max_tokens").GetInt32());
            Assert.False(body.TryGetProperty("tools", out _));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(data, Encoding.UTF8, sse ? "text/event-stream" : "application/json")
            };
        }
    }

    private sealed class Trial : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-local-admission-");
        private readonly HubDatabase _db;
        public readonly HubBudgets Ledger;
        public readonly string Id;
        public readonly LoopbackModel Config;
        public readonly TurnRequest Request;

        public Trial(int? context = 256)
        {
            _db = new HubDatabase(_root.FullName);
            Id = new HubAccounts(_db).InitializeAdmin("owner", Guid.NewGuid().ToString("N")).UserId;
            Ledger = new(_db);
            Ledger.SetLimit("organization", 4096);
            Config = new(new Uri("http://127.0.0.1:7777/v1"), "tiny", context, 64);
            Request = new(Config.Profile("hub-local"), [new(Role.User, "question")], []);
        }

        public async Task<List<TurnEvent>> Execute(Reply reply, TurnRequest? request = null)
        {
            using var inner = new LoopbackInference(Config, reply);
            var loop = Ledger.Wrap(Id, inner, Config.Policy(Request.Provider));
            var events = new List<TurnEvent>();
            await foreach (var item in loop.RunAsync(request ?? Request, (_, _) =>
                throw new InvalidOperationException("No tools may execute."), TestContext.Current.CancellationToken))
                events.Add(item);
            return events;
        }

        public void Dispose()
        {
            _db.Dispose();
            _root.Delete(recursive: true);
        }
    }

    private const string Choice = """{"choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}]}""";
    private const string Delta = """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""";
    private const string Usage = """{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":2,"total_tokens":14}}""";

    [Fact]
    public async Task ExactUsagePrecedesMessageAndMissingUsageChargesTheReservation()
    {
        using var trial = new Trial();
        var events = await trial.Execute(new($"data: {Delta}\n\ndata: {Usage}\n\ndata: [DONE]\n\n", true));
        Assert.Equal([TurnEventKind.Text, TurnEventKind.Usage, TurnEventKind.Message], events.Select(e => e.Kind));
        Assert.Equal("hi", events[^1].Message!.Text);
        var response = await trial.Execute(new(Choice, false));
        Assert.Equal("answer", Assert.Single(response).Message!.Text);
        var report = trial.Ledger.Summary(trial.Id).Member;
        Assert.Equal(14, report.Actual);
        Assert.Equal(334, report.Charged);
        Assert.Equal(320, report.Conservative);
        Assert.Equal(0, report.Reserved);
    }

    [Fact]
    public async Task ApprovalAndHistoryChecksHappenBeforeDispatch()
    {
        using var reply = new Reply(Choice, false);
        using var trial = new Trial();
        var original = trial.Request;
        foreach (var request in new[]
        {
            original with { Provider = original.Provider with { BaseUrl = "http://127.0.0.1:9000/v1" } },
            original with { Provider = original.Provider with { Model = "other" } },
            original with { Fallback = original.Provider },
            original with { Tools = [new ToolDefinition("read", "read", "{}", true)] },
            original with { History = [new ChatMessage(Role.Tool, "private")] },
            original with { History = [new ChatMessage(Role.User, new string('x', 2049))] }
        })
            await Assert.ThrowsAsync<HubException>(() => trial.Execute(reply, request));
        using var unverified = new Trial(null);
        await Assert.ThrowsAsync<HubException>(() => unverified.Execute(reply));
        Assert.Equal(0, reply.Calls);
        Assert.Equal(0, trial.Ledger.Summary(trial.Id).Member.Requests);
    }

    [Fact]
    public async Task IncompleteDuplicateToolAndOverLimitResponsesNeverRetryOrSettleAsExact()
    {
        using var trial = new Trial();
        foreach (var payload in new[]
        {
            $"data: {Delta}\n\n",
            $"data: {Delta}\n\ndata: {Usage}\n\ndata: {Usage}\n\ndata: [DONE]\n\n",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n",
            $"data: {Delta}\n\ndata: {{\"choices\":[],\"usage\":{{\"prompt_tokens\":1,\"completion_tokens\":65}}}}\n\ndata: [DONE]\n\n"
        })
        {
            using var reply = new Reply(payload, true);
            await Assert.ThrowsAsync<HubException>(() => trial.Execute(reply));
            Assert.Equal(1, reply.Calls);
        }
        var report = trial.Ledger.Summary(trial.Id).Organization;
        Assert.Equal(1280, report.Conservative);
        Assert.Equal(0, report.Reserved);
    }
}
