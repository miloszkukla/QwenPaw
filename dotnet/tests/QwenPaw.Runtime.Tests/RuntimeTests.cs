using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed class RuntimeTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-runtime-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private readonly TestLoop _loop = new();
    private readonly TestWorkspace _workspace = new();
    private readonly PawRuntime _runtime;

    public RuntimeTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("fixture", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "test"));
        _store.SaveAgent(new("main", "Main", "Welcome", "fixture"));
        _store.SaveChat(_chat);
        _runtime = new(_root.FullName, _store, _loop, _ => _workspace);
    }

    private static async Task<ToolApproval> WaitForApprovalAsync(LiveRun run)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        await foreach (var frame in run.WatchAsync(limit.Token))
            if (frame.Approval != null) return frame.Approval;
        throw new InvalidOperationException(run.Snapshot.Info.Error ?? "Expected an approval.");
    }

    [Fact]
    public void ProjectAdmissionRequiresTheBoundLocalSessionAndReviewedNonDelegatingFileTools()
    {
        var tool = new ToolBinding(new("project_read", "Read", "{}", true),
            (_, _) => throw new InvalidOperationException("No call expected.")) { Review = _ => new() };
        void Reject(ChatSpec chat, params ToolBinding[] bindings) =>
            Assert.Throws<InvalidOperationException>(() => _runtime.StartProject(chat, "Read", null, bindings));
        Reject(_chat);
        Reject(_chat, tool, tool);
        Reject(_chat, tool with { Definition = tool.Definition with { Name = "execute_shell_command" } });
        Reject(_chat, tool with { Definition = tool.Definition with { RequiresApproval = false } });
        Reject(_chat, tool with { Review = null });
        Reject(_chat, tool with { Delegates = true });
        Reject(_chat, tool with { OffloadTimeout = TimeSpan.FromSeconds(1) });
        Reject(_chat with { AgentId = "other" }, tool);
        Reject(_chat with { SessionId = "different" }, tool);
        Reject(_chat with { StorageId = "different" }, tool);
        foreach (var other in new[]
        {
            ChatSpec.Create("main", source: "scheduled"), ChatSpec.Create("main", source: "import-codex"),
            ChatSpec.Create("main", userId: "another-user"), ChatSpec.Create("main", channel: "telegram")
        })
        {
            _store.SaveChat(other);
            Reject(other, tool);
        }
        _store.SaveAgent(_store.Agents().Single() with { ToolsEnabled = false });
        Reject(_chat, tool);
        Assert.Empty(_store.Runs());
        Assert.Empty(_store.History(_chat.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MandatoryApprovalsSurviveRoutineDecisionsAndDecisionTransportFailures(bool available)
    {
        int calls = 0;
        await using var runtime = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace)
        {
            CreateDecisionClient = _ => new(new("fixture", ReviewEnabled: true), (payload, _) =>
            {
                calls++;
                if (!available) throw new HttpRequestException("offline");
                var request = System.Text.Json.JsonElement.Parse(payload.Span);
                var answers = request.GetProperty("questions").EnumerateObject().ToDictionary(p => p.Name,
                    p => p.Name == "impact" ? (object)new
                    {
                        type = "choice", choice = "routine", confidence = .98,
                        probabilities = new { read_only = .01, routine = .97, risky = .01, unclear = .01 }
                    } : new { type = "noul", noul = .01 });
                return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new { model = "fixture", answers, usage = new { input_tokens = 20, output_tokens = 0 } }));
            })
        };
        var live = runtime.Start(_chat.Id, "Write a report");
        var approval = await WaitForApprovalAsync(live);
        Assert.Equal(1, calls);
        Assert.NotEmpty(approval.Warning!);
        Assert.Equal(0, _workspace.Invocations);
        Assert.True(runtime.Decide(_chat.Id, approval.RunId, approval.Id, false));
        var result = await live.Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(0, _workspace.Invocations);
        Assert.Equal(available, result.UsageSlices!.Any(s => s.Purpose == "decision-review"));
        Assert.Equal(available ? 40 : 20, result.Usage!.InputTokens);
    }

    [Theory]
    [InlineData(true, 12, 3)]
    [InlineData(false, 12, 3)]
    [InlineData(true, 2, 2)]
    [InlineData(false, 1, 1)]
    public async Task CompletionChecksRefreshOneTurnWithinTheRemainingStepBudget(bool scroll, int limit, int replies)
    {
        new LoopOptions(CompletionCheck: true, Reminders: 2, Prompt: "Check formatting.").Save(_store, "main");
        new ScrollOptions(Enabled: scroll).Save(_store, "main");
        _store.SaveAgent(_store.Agents().Single() with { MaxSteps = limit });
        var loop = new GateLoop();
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => _workspace);
        var result = await runtime.Start(_chat.Id, "real request").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(replies, loop.Requests.Count);
        for (int i = 1; i < loop.Requests.Count; i++)
        {
            var request = loop.Requests[i];
            Assert.Equal(limit - i, request.MaxSteps);
            Assert.Equal("Check formatting.", request.History.Last().Text);
            Assert.Equal("rubric_evaluation", request.History.Last().ContextTag);
            Assert.Equal($"answer {i}", request.History[^2].Text);
        }
        Assert.Single(_store.History(_chat.Id), m => m.IsRequest);
        Assert.Equal(replies - 1, _store.History(_chat.Id).Count(m => m.ContextTag == "rubric_evaluation"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepetitionIsPerRunAndSuppressesRepeatedSideEffectsBeforeStopping(bool enabled)
    {
        new LoopOptions(Repetition: enabled, CompletionCheck: true).Save(_store, "main");
        var loop = new GateLoop { Repeat = true };
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => _workspace);
        for (int i = 1; i <= 2; i++)
        {
            var outcome = await runtime.Start(_chat.Id, "use the tool").Completion.WaitAsync(Token);
            Assert.Equal(enabled ? RunState.Failed : RunState.Completed, outcome.State);
            Assert.Equal(i * (enabled ? 2 : 5), _workspace.Invocations);
            Assert.Equal(i, loop.Requests.Count);
            if (enabled)
            {
                Assert.Contains("Stopped after 4", outcome.Error);
                var messages = _store.History(_chat.Id).Where(m => m.Role == Role.Tool).TakeLast(2).ToList();
                Assert.All(messages, m => Assert.True(m.IsError));
                Assert.Contains("different approach", messages[0].Text);
                Assert.Contains("Stopped after 4", messages[1].Text);
            }
        }
    }

    [Fact]
    public async Task RestrictedModelCallsAndAutomationCannotTriggerCompletionChecks()
    {
        new LoopOptions(CompletionCheck: true).Save(_store, "main");
        var loop = new GateLoop();
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => _workspace);
        var other = ChatSpec.Create("main", source: "automation");
        _store.SaveChat(other);
        await runtime.Start(_chat.Id, "first", options: RunOptions.ScrollOnly()).Completion.WaitAsync(Token);
        await runtime.Start(_chat.Id, "second", options: new(EnableTools: false)).Completion.WaitAsync(Token);
        await runtime.Start(other.Id, "third").Completion.WaitAsync(Token);
        Assert.Equal(3, loop.Requests.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopOptions(Reminders: 11).Save(_store, "main"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovedCallRunsOnceAndRebuildsFromSqlite(bool approve)
    {
        var run = _runtime.Start(_chat.Id, "first message");
        var approval = await WaitForApprovalAsync(run);
        Assert.Equal(RunState.WaitingForApproval, _store.Runs().Single().State);
        Assert.Equal("write_file", approval.Call.Name);
        Assert.Equal("""{"file_path":"output.md","content":"checked"}""", approval.Call.Arguments);
        Assert.False(_runtime.Decide("other", approval.RunId, approval.Id, true));
        Assert.False(_runtime.Decide(_chat.Id, "other", approval.Id, true));
        Assert.False(_runtime.Decide(_chat.Id, approval.RunId, "other", true));
        Assert.True(_runtime.Decide(_chat.Id, approval.RunId, approval.Id, approve));
        Assert.False(_runtime.Decide(_chat.Id, approval.RunId, approval.Id, true));
        var result = await run.Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.Equal(approve ? 1 : 0, _workspace.Invocations);
        var saved = _store.History(_chat.Id);
        Assert.Equal([Role.User, Role.Assistant, Role.Tool, Role.Assistant], saved.Select(m => m.Role));
        Assert.Equal(!approve, saved[2].IsError);
        Assert.Equal("Hello world", EvictionIndex.VisibleText(saved[3]));
        Assert.False(saved[3].IsPartial);
        Assert.Equal(saved[2].Text, _loop.SecondRequest!.Last().Text);
        Assert.Equal(new TokenUsage(20, 7, 2), result.Usage);
        Assert.Equal("first message", _store.GetChat(_chat.Id)!.Name);
        Assert.True(run.Snapshot.IsTerminal);
        Assert.Null(_runtime.Find(_chat.Id));
    }

    [Fact]
    public async Task ObserverDetachmentDoesNotStopWorkAndStaleCancelCannotStopSuccessor()
    {
        var run = _runtime.Start(_chat.Id, "first");
        var pending = await WaitForApprovalAsync(run);
        Assert.Throws<ChatBusyException>(() => _runtime.Start(_chat.Id, "concurrent"));
        await using var other = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace);
        Assert.Throws<ChatBusyException>(() => other.Start(_chat.Id, "concurrent from another process"));
        Assert.Equal(RunState.WaitingForApproval, _store.Runs().Single().State);
        Assert.True(_runtime.Stop(_chat.Id, pending.RunId));
        Assert.False(_runtime.Decide(_chat.Id, pending.RunId, pending.Id, true));
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        var next = _runtime.Start(_chat.Id, "second");
        var nextApproval = await WaitForApprovalAsync(next);
        Assert.False(_runtime.Stop(_chat.Id, pending.RunId));
        Assert.True(_runtime.Decide(_chat.Id, nextApproval.RunId, nextApproval.Id, false));
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.Equal(0, _workspace.Invocations);
    }

    [Fact]
    public async Task ExpirationAndUnattendedCallsDenyMutations()
    {
        await using var runtime = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace)
        {
            ApprovalTimeout = TimeSpan.FromMilliseconds(30)
        };
        var first = runtime.Start(_chat.Id, "test");
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        var next = _runtime.Start(_chat.Id, "cron", options: new(Interactive: false));
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.Equal(0, _workspace.Invocations);
        Assert.All(_store.History(_chat.Id).Where(m => m.Role == Role.Tool), m => Assert.True(m.IsError));
    }

    [Fact]
    public async Task LostProcessKeepsPartialAndNeverReplaysTheTool()
    {
        _store.SaveRun(new("lost", _chat.Id, "fixture", "test", RunState.WaitingForApproval, DateTimeOffset.UtcNow));
        _store.Append(_chat.Id, new(Role.User, "old"), "lost");
        _store.Append(_chat.Id, new(Role.Assistant, "unfinished", IsPartial: true), "lost");
        await using var recovered = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace);
        Assert.Equal(RunState.Interrupted, _store.Runs().Single().State);
        Assert.True(_store.History(_chat.Id).Last().IsPartial);
        Assert.Equal(0, _workspace.Invocations);
    }

    [Fact]
    public async Task StreamFailureSavesPartialAndLeavesItOutOfTheNextPrompt()
    {
        _loop.Fail = true;
        var run = _runtime.Start(_chat.Id, "go", options: new(Interactive: false));
        Assert.Equal(RunState.Failed, (await run.Completion.WaitAsync(Token)).State);
        Assert.True(_store.History(_chat.Id).Last().IsPartial);
        Assert.Equal("Hello ", _store.History(_chat.Id).Last().Text);
        _loop.Fail = false;
        var next = _runtime.Start(_chat.Id, "another", options: new(Interactive: false));
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.DoesNotContain(_loop.SecondRequest!, message => message.IsPartial);
    }

    [Fact]
    public async Task InitialTransportHistoryDoesNotExposeTheArchivedTranscript()
    {
        new ScrollOptions(GenerateSummaries: false).Save(_store, "main");
        _store.Append(_chat.Id, new(Role.User, "HISTORY-SENTINEL"));
        _store.Append(_chat.Id, new(Role.Assistant, "recorded"));
        _store.Append(_chat.Id, new(Role.User, "current question"));
        _store.Append(_chat.Id, new(Role.Assistant, "answer"));
        await _runtime.CompactAsync(_chat.Id, cancellationToken: Token);
        var run = _runtime.Start(_chat.Id, "continue", options: new(Interactive: false));
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.DoesNotContain(_loop.FirstRequest!, m => m.Text.Contains("HISTORY-SENTINEL"));
        Assert.Contains(_loop.FirstRequest!, m => m.Text.Contains("[context compressed]"));
        Assert.Contains(_loop.FirstRequest!, m => m.Text == "continue");
        Assert.DoesNotContain(_loop.SecondRequest!, m => m.Text.Contains("HISTORY-SENTINEL"));
        Assert.Contains(_store.History(_chat.Id), m => m.Text.Contains("HISTORY-SENTINEL"));
    }

    [Fact]
    public async Task CompactionUsesTheChosenSummaryModelWithoutAChatOrTools()
    {
        _store.SaveProvider(new("secondary", "Secondary", ProviderKind.OpenAI, "https://example.invalid", "small"));
        new ScrollOptions(SummaryProviderId: "secondary").Save(_store, "main");
        _store.Append(_chat.Id, new(Role.User, "Keep the red box closed"));
        _store.Append(_chat.Id, new(Role.Assistant, "Understood."));
        _store.Append(_chat.Id, new(Role.User, "Next question"));
        _store.Append(_chat.Id, new(Role.Assistant, "Next reply"));
        var result = await _runtime.CompactAsync(_chat.Id, cancellationToken: Token);
        Assert.Equal(2, result.Evicted);
        Assert.NotEmpty(_loop.Helpers);
        Assert.All(_loop.Helpers, request =>
        {
            Assert.Equal("secondary", request.Provider.Id);
            Assert.Empty(request.Tools);
            Assert.Null(request.Fallback);
            Assert.Equal([Role.System, Role.User], request.History.Select(m => m.Role));
            Assert.Contains("in English", request.History[0].Text);
            Assert.Contains("red box", request.History[1].Text);
        });
        Assert.Single(_store.Chats("main"));
        Assert.Equal(4, _store.History(_chat.Id).Count);
        var costs = Assert.Single(_store.UsageReport().Rows);
        Assert.Equal("secondary", costs.ProviderId);
        Assert.Equal("scroll", costs.Purpose);
        Assert.Equal(11L * _loop.Helpers.Count, costs.TotalTokens);
    }

    [Fact]
    public async Task VisualCompressionWithoutChallengeRetainsNativeHistory()
    {
        var run = _runtime.Start(_chat.Id, "first", options: new(Interactive: false,
            VisualEffort: QwenPaw.Visual.VisualEffort.High));
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Empty(_loop.Helpers);
        Assert.Contains(_loop.FirstRequest!, m => m.Text == "first");
        Assert.DoesNotContain(_loop.FirstRequest!, m => m.ContextTag == "visual_history");
        Assert.Equal("image_probe_required", _runtime.LastVisualReceipt(_chat.Id)?.Reason);
        Assert.False(new ChatMessage(Role.User, "image") { ContextTag = "visual_history" }.IsRequest);
    }

    [Fact]
    public async Task LateSubscriberReceivesOneTerminalFrame()
    {
        var run = _runtime.Start(_chat.Id, "go", options: new(Interactive: false));
        await run.Completion.WaitAsync(Token);
        var frames = await run.WatchAsync(Token).ToListAsync(Token);
        Assert.True(Assert.Single(frames).IsTerminal);
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _store.Dispose();
        _root.Delete(true);
    }

    private sealed class TestWorkspace : IWorkspace
    {
        public string Root => ".";
        public int Invocations { get; private set; }
        public IReadOnlyList<ToolDefinition> Tools => [new("write_file", "Write", "{}", true), new("check", "Check", "{}")];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) => Task.FromResult("Context");

        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations++;
            return Task.FromResult(new ChatMessage(Role.Tool, "Done"));
        }
    }

    private sealed class GateLoop : IAgentLoop
    {
        public List<TurnRequest> Requests { get; } = [];
        public bool Repeat { get; init; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Repeat)
            {
                for (int i = 0; i < 5; i++)
                {
                    var call = new ToolCall(Guid.NewGuid().ToString("N"), "check", i % 2 == 0 ? "{}" : "{ }");
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                    yield return new(TurnEventKind.Message, Message: await execute(call, cancellationToken));
                }
            }
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, $"answer {Requests.Count}"));
        }
    }

    private sealed class TestLoop : IAgentLoop
    {
        public bool Fail { get; set; }
        public List<TurnRequest> Helpers { get; } = [];
        public IReadOnlyList<ChatMessage>? FirstRequest { get; private set; }
        public IReadOnlyList<ChatMessage>? SecondRequest { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(["test"]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (request.RefreshContext is not { } refresh)
            {
                Helpers.Add(request);
                yield return new(TurnEventKind.Usage, Usage: new(9, 2));
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "No summary."));
                yield break;
            }
            FirstRequest = request.History;
            await refresh(false, cancellationToken);
            var call = new ToolCall(Guid.NewGuid().ToString("N"), "write_file",
                """{"file_path":"output.md","content":"checked"}""");
            yield return new(TurnEventKind.Usage, Usage: new(12, 3));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
            var result = await execute(call, cancellationToken);
            yield return new(TurnEventKind.Message, Message: result);
            SecondRequest = await refresh(false, cancellationToken);
            yield return new(TurnEventKind.Text, "Hello ");
            if (Fail) throw new InvalidDataException("Disconnected");
            yield return new(TurnEventKind.Text, "world");
            yield return new(TurnEventKind.Usage, Usage: new(8, 4, 2));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "Hello world\n⟦ Test | done ⟧"));
        }
    }
}
