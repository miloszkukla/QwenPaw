using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class TokenUsageToolTests : IDisposable
{
    private const string ToolName = "get_token_usage";
    private const string Secret = "PRIVATE_FIXTURE";
    private static readonly DateTimeOffset Midnight = new(2080, 2, 28, 18, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2080, 2, 29);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Fixture/Plus0530",
        TimeSpan.FromMinutes(330), "Fixture", "Fixture");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-token-tool-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main", Secret);
    private readonly ChatSpec _sibling = ChatSpec.Create("main", Secret) with { Archived = true };
    private readonly ChatSpec _foreign = ChatSpec.Create("other", Secret);
    private readonly List<TokenUsageQuery> _queries = [];

    public TokenUsageToolTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("primary", Secret, ProviderKind.OpenAI, "https://offline.invalid", "shared"));
        _store.SaveAgent(new("main", Secret, Secret, "primary"));
        _store.SaveAgent(new("other", Secret, Secret, "primary"));
        _store.SaveChat(_chat);
        _store.SaveChat(_sibling);
        _store.SaveChat(_foreign);
        new ScrollOptions(Enabled: false).Save(_store, "main");
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    private static RunInfo Run(ChatSpec chat, DateTimeOffset start, TokenUsage? usage = null) =>
        new(Guid.NewGuid().ToString("N"), chat.Id, "primary", "shared", RunState.Completed, start, start, usage, Secret);

    private void Seed()
    {
        _store.SaveRun(Run(_chat, Midnight.AddDays(-40), new(500, 1)));
        _store.SaveRun(Run(_chat, Midnight.AddTicks(-1)) with
        {
            UsageSlices =
            [
                new("primary", "shared", "chat", new(100, 7, 10)),
                new("primary", "shared", "chat", new(3, 1, 1), Midnight),
                new("fallback", "shared", "chat", new(9, 9, 2), Midnight.AddMinutes(2)),
                new("secondary", "compact", "scroll", new(20, 1, 1), Midnight.AddMinutes(3)),
                new("fallback", "shared", "review", new(4, 3), Midnight.AddMinutes(4))
            ]
        });
        _store.SaveRun(Run(_chat, Midnight.AddDays(1).AddTicks(-1), new(11, 2, 4)));
        _store.SaveRun(Run(_chat, Midnight));
        _store.SaveRun(Run(_chat, Midnight.AddDays(1), new(250, 3)));
        _store.SaveRun(Run(_sibling, Midnight, new(800, 100, 123)));
        _store.SaveRun(Run(_foreign, Midnight, new(9000, 900)) with { ProviderId = Secret, Model = Secret });
        _store.Append(_sibling.Id, new(Role.User, Secret));
        _store.Append(_foreign.Id, new(Role.User, Secret));
    }

    private async Task<TokenUsageReport> Query(TokenUsageQuery q, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _queries.Add(q);
        var report = await _store.UsageReportAsync(new(q.AgentId, q.ChatId, q.From, q.To, q.ProviderId, q.ModelName, TimeZone: q.TimeZone), token);
        token.ThrowIfCancellationRequested();
        return new TokenUsageReport(report.Runs, report.Daily.Select(d =>
            new TokenUsagePoint(d.Date, d.ProviderId, d.Model, d.InputTokens, d.OutputTokens, d.CachedTokens)).ToArray());
    }

    private async Task<FixtureLoop> AskAsync(string arguments, ChatSpec? chat = null, RunOptions? options = null,
        bool wired = true, Func<TokenUsageQuery, CancellationToken, Task<TokenUsageReport>>? query = null)
    {
        chat ??= _chat;
        var loop = new FixtureLoop(arguments);
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => new Workspace())
        {
            QueryTokenUsage = wired ? query ?? Query : null,
            UsageClock = new FixtureClock(),
            UsageTimeZone = () => Zone
        };
        var live = runtime.Start(chat.Id, Secret, options: options);
        var result = await live.Completion.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(Role.Tool, loop.Result.Role);
        Assert.Equal(ToolName, loop.Result.ToolName);
        Assert.Equal("receipt", loop.Result.ToolCallId);
        Assert.DoesNotContain(_chat.Id, loop.Result.Text);
        Assert.DoesNotContain(_sibling.Id, loop.Result.Text);
        Assert.DoesNotContain(_foreign.Id, loop.Result.Text);
        Assert.DoesNotContain(Secret, loop.Result.Text);
        Assert.DoesNotContain(result.Id, loop.Result.Text);
        return loop;
    }

    private static JsonElement Json(FixtureLoop loop)
    {
        Assert.False(loop.Result.IsError, loop.Result.Text);
        return JsonElement.Parse(loop.Result.Text);
    }

    private static long Number(JsonElement element, string property) => element.GetProperty(property).GetInt64();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyObjectPreservesExactlyTheAllTimeChatShapeWithoutCallingAReport(bool wired)
    {
        Seed();
        var loop = await AskAsync("{}", wired: wired);
        Assert.Equal("""{"input":897,"output":27}""", loop.Result.Text);
        Assert.False(loop.Result.IsError);
        Assert.Empty(_queries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilteredChatIncludesFallbackScrollAndLegacyUsageOnceAndSeparatesProviderNames(bool wired)
    {
        Seed();
        var loop = await AskAsync("""{"days":2}""", wired: wired);
        var value = Json(loop);
        Assert.Equal("chat", value.GetProperty("scope").GetString());
        Assert.Equal(Zone.Id, value.GetProperty("timezone").GetString());
        Assert.Equal("2080-02-28", value.GetProperty("from").GetString());
        Assert.Equal("2080-02-29", value.GetProperty("to").GetString());
        Assert.Equal(147, Number(value, "input"));
        Assert.Equal(23, Number(value, "output"));
        Assert.Equal(18, Number(value, "cached"));
        Assert.Equal(170, Number(value, "total"));
        Assert.Equal(3, Number(value, "runs"));
        Assert.False(value.TryGetProperty("agent_id", out _));
        Assert.False(value.TryGetProperty("chat_id", out _));
        var groups = value.GetProperty("by_model").EnumerateArray().ToArray();
        Assert.Equal(["primary", "fallback", "secondary"], groups.Select(g => g.GetProperty("provider_id").GetString()));
        Assert.Equal(["shared", "shared", "compact"], groups.Select(g => g.GetProperty("model_name").GetString()));
        Assert.Equal([124L, 25L, 21L], groups.Select(g => Number(g, "total")));
        var dates = value.GetProperty("by_date").EnumerateArray().ToArray();
        Assert.Equal(["2080-02-28", "2080-02-29"], dates.Select(d => d.GetProperty("date").GetString()));
        Assert.Equal([107L, 63L], dates.Select(d => Number(d, "total")));
        Assert.Equal(0, Number(value, "omitted_models"));
        Assert.Equal(0, Number(value, "omitted_dates"));
        if (wired)
            Assert.Equal(new TokenUsageQuery("main", _chat.Id, Today.AddDays(-1), Today, null, null, Zone),
                Assert.Single(_queries));
        else Assert.Empty(_queries);
    }

    [Fact]
    public async Task ExplicitAgentScopeAggregatesOnlyTheBoundOwnerIncludingArchivedChats()
    {
        Seed();
        var loop = await AskAsync("""{"scope":"agent"}""");
        var value = Json(loop);
        Assert.Equal("agent", value.GetProperty("scope").GetString());
        Assert.Equal(947, Number(value, "input"));
        Assert.Equal(123, Number(value, "output"));
        Assert.Equal(141, Number(value, "cached"));
        Assert.Equal(4, Number(value, "runs"));
        Assert.Equal(new TokenUsageQuery("main", null, Today.AddDays(-29), Today, null, null, Zone), Assert.Single(_queries));
        var tool = Assert.IsType<ToolDefinition>(loop.Definition);
        Assert.False(tool.RequiresApproval);
        var schema = JsonElement.Parse(tool.Schema);
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        var properties = schema.GetProperty("properties");
        Assert.Equal(["chat", "agent"], properties.GetProperty("scope").GetProperty("enum").EnumerateArray().Select(p => p.GetString()));
        Assert.False(properties.TryGetProperty("agent_id", out _));
        Assert.False(properties.TryGetProperty("chat_id", out _));
    }

    [Theory]
    [InlineData("""{"scope":"chat"}""", 147, 23, 3, 30)]
    [InlineData("""{"days":1}""", 47, 16, 3, 1)]
    [InlineData("""{"days":365}""", 647, 24, 4, 365)]
    [InlineData("""{"model_name":"shared"}""", 127, 22, 3, 30)]
    [InlineData("""{"provider_id":"secondary"}""", 20, 1, 1, 30)]
    [InlineData("""{"provider_id":"fallback","model_name":"shared","days":1}""", 13, 12, 1, 1)]
    [InlineData("""{"provider_id":"fallback","model_name":"compact"}""", 0, 0, 0, 30)]
    [InlineData("""{"provider_id":"PRIMARY"}""", 0, 0, 0, 30)]
    [InlineData("""{"model_name":"Shared"}""", 0, 0, 0, 30)]
    [InlineData("""{"model_name":"*"}""", 0, 0, 0, 30)]
    public async Task FiltersAreExactAndIntersectAcrossInclusiveProfileDays(string request, int input, int output, int runs, int days)
    {
        Seed();
        var value = Json(await AskAsync(request));
        Assert.Equal(input, Number(value, "input"));
        Assert.Equal(output, Number(value, "output"));
        Assert.Equal(runs, Number(value, "runs"));
        Assert.Equal(Today.AddDays(1 - days), Assert.Single(_queries).From);
        if (runs != 0) return;
        Assert.Empty(value.GetProperty("by_model").EnumerateArray());
        Assert.Empty(value.GetProperty("by_date").EnumerateArray());
    }

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Midnight.AddHours(1);
    }

    private sealed class Workspace : IWorkspace
    {
        public string Root => ".";
        public IReadOnlyList<ToolDefinition> Tools => [];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) => Task.FromResult("");
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The usage tool must never dispatch workspace actions.");
    }

    private sealed class FixtureLoop(string arguments) : IAgentLoop
    {
        internal ToolDefinition? Definition { get; private set; }
        internal ChatMessage Result { get; private set; } = null!;

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(["shared"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Definition = request.Tools.SingleOrDefault(tool => tool.Name == ToolName);
            var call = new ToolCall("receipt", ToolName, arguments);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
            Result = await execute(call, cancellationToken);
            yield return new(TurnEventKind.Message, Message: Result);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "done"));
        }
    }
}
