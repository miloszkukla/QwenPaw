using System.Runtime.CompilerServices;
using QwenPaw.Core;

namespace QwenPaw.Hub.Tests;

public sealed class HubBudgetTests : IDisposable
{
    private static readonly ProviderProfile Primary = new("main", "Primary", ProviderKind.OpenAI,
        "https://primary.invalid", "a", ContextSize: 10, MaxTokens: 5);
    private static readonly ProviderProfile Fallback = Primary with { Id = "fallback", Model = "b" };
    private static readonly TurnRequest Request = new(Primary, [], [], MaxSteps: 2, Fallback: Fallback);
    private static readonly HubBudgetPolicy Verified = new(100, Verified: true, CompleteUsage: true);
    private static readonly TurnEvent Usage = new(TurnEventKind.Usage, Usage: new(6, 3, 2));
    private static readonly TurnEvent Final = new(TurnEventKind.Message, Message: new(Role.Assistant, "done"));
    private static readonly string Password = Guid.NewGuid().ToString("N");

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-budget-");
    private readonly Clock _clock = new();
    private readonly HubDatabase _db;
    private readonly HubAccounts _accounts;
    private readonly HubBudgets _budgets;
    private readonly string _user;

    public HubBudgetTests()
    {
        _db = new HubDatabase(_root.FullName, _clock);
        _accounts = new HubAccounts(_db);
        _user = _accounts.InitializeAdmin("owner", Password).UserId;
        _budgets = new HubBudgets(_db);
    }

    [Fact]
    public void NullOverrideIsDistinctFromInheritanceAndZeroBlocksAllAdmissions()
    {
        _budgets.SetLimit(HubBudgets.DefaultMember, 200);
        _budgets.SetLimit(HubBudgets.Organization, 1000);
        var summary = _budgets.Summary(_user);
        Assert.True(summary.Member.InheritsBudget);
        Assert.Equal(200L, summary.Member.Remaining);
        Assert.Equal(1000L, summary.Organization.Remaining);
        _budgets.SetLimit(_user, null);
        _budgets.SetLimit(HubBudgets.DefaultMember, 0);
        var member = _budgets.Summary(_user).Member;
        Assert.False(member.InheritsBudget);
        Assert.Null(member.TokenLimit);
        var pending = _budgets.Reserve(_user, Request, Verified);
        _budgets.SetLimit(_user, null, inherit: true);
        member = _budgets.Summary(_user).Member;
        Assert.Equal(0L, member.Remaining);
        Assert.Equal(100L, member.Reserved);
        Assert.Equal(429, Assert.Throws<HubException>(() => _budgets.Reserve(_user, Request, Verified)).Status);
        _budgets.Settle(pending, exact: false);
        Assert.Equal(0L, _budgets.Summary(_user).Member.Charged);
        Assert.Equal(400, Assert.Throws<HubException>(() => _budgets.SetLimit(_user, -1)).Status);
        Assert.Equal(404, Assert.Throws<HubException>(() => _budgets.SetLimit("unknown", 1)).Status);
    }

    [Fact]
    public async Task CompetingReservationsCannotSpendTheSameOrganizationCapacity()
    {
        var other = _accounts.CreateUser("second", Password).UserId;
        _budgets.SetLimit(HubBudgets.Organization, 150);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HubBudgetReservation?> Attempt(string user)
        {
            await start.Task;
            try
            {
                return _budgets.Reserve(user, Request, Verified);
            }
            catch (HubException ex) when (ex.Code == "hub_budget_exceeded")
            {
                return null;
            }
        }

        var first = Attempt(_user);
        var second = Attempt(other);
        start.SetResult();
        var winner = Assert.Single((await Task.WhenAll(first, second)).OfType<HubBudgetReservation>());
        var report = new HubBudgets(_db).Report();
        Assert.Equal(1L, report.Organization.Requests);
        Assert.Equal(50L, report.Organization.Remaining);
        Assert.Equal(100L, report.Members.Sum(m => m.Reserved));

        _budgets.Dispatch(winner);
        _budgets.Record(winner, Primary, new(5, 6));
        _budgets.Settle(winner, exact: true);
        _budgets.Settle(winner, exact: false);
        Assert.Equal(139L, _budgets.Report().Organization.Remaining);
    }

    [Fact]
    public void DisablingAnAccountDuringAdmissionPreventsDispatch()
    {
        var user = _accounts.CreateUser("second", Password).UserId;
        var pending = _budgets.Reserve(user, Request, Verified);
        _accounts.UpdateUser(user, disabled: true);
        Assert.Equal(403, Assert.Throws<HubException>(() => _budgets.Dispatch(pending)).Status);
        _budgets.Settle(pending, exact: false);
        Assert.Equal(403, Assert.Throws<HubException>(() => _budgets.Reserve(user, Request, Verified)).Status);
        Assert.Equal(0L, _budgets.Report().Organization.Charged);
    }

    [Fact]
    public void RestartReleasesUnsentRequestsAndChargesDispatchedOnesOnce()
    {
        _budgets.SetLimit(HubBudgets.DefaultMember, 250);
        _budgets.Reserve(_user, Request, Verified);
        var active = _budgets.Reserve(_user, Request, Verified);
        _budgets.Dispatch(active);
        _budgets.Record(active, Primary, new(4, 2));
        _db.Dispose();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var db = new HubDatabase(_root.FullName, _clock);
            var recovered = new HubBudgets(db);
            var status = recovered.Summary(_user).Member;
            Assert.Equal(2L, status.Requests);
            Assert.Equal(6L, status.Actual);
            Assert.Equal(0L, status.Reserved);
            Assert.Equal(100L, status.Charged);
            Assert.Equal(100L, status.Conservative);
            Assert.Equal(150L, status.Remaining);
        }
    }

    [Fact]
    public void MonthlyBalanceIsFrozenAtReservationAcrossMidnight()
    {
        _budgets.SetLimit(_user, 100);
        var january = _budgets.Reserve(_user, Request, Verified);
        _budgets.Dispatch(january);
        _clock.Now = _clock.Now.AddSeconds(1);
        _budgets.Settle(january, exact: false);
        var summary = _budgets.Summary(_user);
        Assert.Equal("UTC", summary.TimeZone);
        Assert.Equal("2026-02", summary.Member.Period);
        Assert.Equal(100L, summary.Member.Remaining);
        Assert.Empty(_budgets.Report().Daily);
        _clock.Now = _clock.Now.AddSeconds(-1);
        Assert.Equal(0L, _budgets.Summary(_user).Member.Remaining);
        Assert.Equal(new HubBudgetDay("2026-01-31", 100), Assert.Single(_budgets.Report().Daily));
    }

    [Fact]
    public async Task FiniteBudgetsRejectMissingUnverifiedAndInapplicableHostBounds()
    {
        _budgets.SetLimit(HubBudgets.Organization, 500);
        var loop = new Script(Usage, Final);
        foreach (var policy in new HubBudgetPolicy?[] { null, new(100), Verified with { Covers = r => r.Fallback == null } })
        {
            var wrapped = _budgets.Wrap(_user, loop, policy, TestContext.Current.CancellationToken);
            var error = await Assert.ThrowsAsync<HubException>(() => DrainAsync(wrapped));
            Assert.True(error.Status is 409 or 403);
        }
        Assert.Equal(0, loop.Calls);
        Assert.Equal(0L, _budgets.Summary(_user).Member.Requests);
    }

    [Fact]
    public async Task UsageAccumulatesAcrossToolStepsAndFallbackWithoutDoubleCountingCache()
    {
        _budgets.SetLimit(_user, 100);
        var tool = new ToolCall("1", "lookup", "{}");
        var loop = new Script(Usage, new(TurnEventKind.Message, Message: new(Role.Assistant, "", [tool])),
            new(TurnEventKind.Status, "switch", ActiveProvider: Fallback),
            new(TurnEventKind.Text, "done"), new(TurnEventKind.Usage, Usage: new(7, 1, 3)), Final);
        var wrapped = _budgets.Wrap(_user, loop, Verified with { Covers = r => r.MaxSteps <= 2 && r.Fallback == Fallback }, TestContext.Current.CancellationToken);
        Assert.Equal(["a"], await wrapped.ListModelsAsync(Primary, TestContext.Current.CancellationToken));
        int executed = 0;
        var events = await DrainAsync(wrapped, (call, _) =>
        {
            executed++;
            Assert.Equal(tool, call);
            Assert.Equal(100L, _budgets.Summary(_user).Member.Reserved);
            return Task.FromResult(new ChatMessage(Role.Tool, "found"));
        });
        Assert.Equal(1, executed);
        Assert.Equal("found", events[2].Message?.Text);
        var report = _budgets.Report();
        Assert.Equal(17L, report.Organization.Actual);
        Assert.Equal(17L, report.Organization.Charged);
        Assert.Equal(0L, report.Organization.Conservative);
        Assert.Equal(83L, Assert.Single(report.Members).Remaining);
        Assert.Equal([new HubBudgetModel("fallback", "b", 7, 1, 3), new HubBudgetModel("main", "a", 6, 3, 2)],
            report.Models);
    }

    [Fact]
    public async Task InterruptedAbandonedAndUntrustedUsageKeepFullCharge()
    {
        var partial = new Script(Usage, Final);
        var wrapped = _budgets.Wrap(_user, partial, Verified, TestContext.Current.CancellationToken);
        await using (var stream = wrapped.RunAsync(Request, NoTool, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(9L, _budgets.Summary(_user).Member.Actual);
        }
        var failing = new Script(Usage) { Fail = true };
        await Assert.ThrowsAsync<IOException>(() => DrainAsync(_budgets.Wrap(_user, failing, Verified, TestContext.Current.CancellationToken)));
        await DrainAsync(_budgets.Wrap(_user, partial, Verified with { CompleteUsage = false }, TestContext.Current.CancellationToken));
        await DrainAsync(_budgets.Wrap(_user, new Script(Final), Verified, TestContext.Current.CancellationToken));
        await DrainAsync(_budgets.Wrap(_user, new Script(Final, Usage, Final), Verified, TestContext.Current.CancellationToken));
        await DrainAsync(_budgets.Wrap(_user, new Script(new TurnEvent(TurnEventKind.Usage, Usage: new(-1, 4)), Final), Verified, TestContext.Current.CancellationToken));
        var member = _budgets.Summary(_user).Member;
        Assert.Equal(600L, member.Conservative);
        Assert.Equal(600L, member.Charged);
        Assert.Equal(36L, member.Actual);
        Assert.Equal(0L, member.Reserved);
    }

    [Fact]
    public async Task StoppingTheHostCancelsAnInFlightTurnAndFencesNewOnes()
    {
        using var stop = new CancellationTokenSource();
        var loop = new Script(Usage, Final);
        var wrapped = _budgets.Wrap(_user, loop, Verified, stop.Token);
        await using var stream = wrapped.RunAsync(Request, NoTool, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await stream.MoveNextAsync());
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DrainAsync(wrapped));
        Assert.Equal(1, loop.Calls);
        Assert.Equal(100L, _budgets.Summary(_user).Member.Conservative);
    }

    [Fact]
    public async Task ObservedOverrunIsChargedAndTheInsufficientPolicyCannotBeReused()
    {
        _budgets.SetLimit(_user, 300);
        var loop = new Script(new TurnEvent(TurnEventKind.Usage, Usage: new(99, 2)), Final);
        var wrapped = _budgets.Wrap(_user, loop, Verified, TestContext.Current.CancellationToken);
        Assert.Equal("hub_budget_bound_exceeded", (await Assert.ThrowsAsync<HubException>(() => DrainAsync(wrapped))).Code);
        Assert.Equal(101L, _budgets.Summary(_user).Member.Charged);
        Assert.Equal("hub_budget_unverified", (await Assert.ThrowsAsync<HubException>(() => DrainAsync(wrapped))).Code);
        Assert.Equal(1, loop.Calls);
    }

    [Fact]
    public async Task ChangedDefaultFencesUnverifiedDispatchButExplicitUnlimitedStillWorks()
    {
        var pending = _budgets.Reserve(_user, Request, null);
        _budgets.SetLimit(HubBudgets.DefaultMember, 500);
        Assert.Equal("hub_budget_unverified", Assert.Throws<HubException>(() => _budgets.Dispatch(pending)).Code);
        _budgets.Settle(pending, exact: false);

        _budgets.SetLimit(_user, null);
        var measured = _budgets.Wrap(_user, new Script(Usage, Final), stopping: TestContext.Current.CancellationToken);
        var uncertain = _budgets.Wrap(_user, new Script(Final), stopping: TestContext.Current.CancellationToken);
        await DrainAsync(measured);
        await DrainAsync(uncertain);
        var member = _budgets.Summary(_user).Member;
        Assert.Null(member.TokenLimit);
        Assert.Equal(60L, member.Conservative);
        Assert.Equal(69L, member.Charged);
        Assert.Equal(9L, member.Actual);
    }

    private static Task<ChatMessage> NoTool(ToolCall call, CancellationToken token) =>
        throw new InvalidOperationException("Unexpected tool call.");

    private static async Task<List<TurnEvent>> DrainAsync(IAgentLoop loop, ExecuteTool? execute = null)
    {
        var events = new List<TurnEvent>();
        await foreach (var item in loop.RunAsync(Request, execute ?? NoTool, TestContext.Current.CancellationToken))
            events.Add(item);
        return events;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 31, 23, 59, 59, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Script(params TurnEvent[] events) : IAgentLoop
    {
        public bool Fail { get; init; }
        public int Calls { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            foreach (var item in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
                foreach (var call in item.Message?.ToolCalls ?? [])
                    yield return new(TurnEventKind.Message, Message: await execute(call, cancellationToken));
            }
            if (Fail)
                throw new IOException("Provider stream interrupted.");
        }
    }

    public void Dispose()
    {
        _db.Dispose();
        _root.Delete(recursive: true);
    }
}
