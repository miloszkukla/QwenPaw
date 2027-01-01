using System.Collections;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class AgentStatsTests
{
    [Theory]
    [InlineData("unknown")]
    [InlineData("MAIN")]
    [InlineData("main' OR 1 = 1 --")]
    [InlineData("main\0other")]
    public async Task MissingAgentNeverWidensTheQuery(string agentId)
    {
        var chat = Chat(Start);
        Append(chat, Role.Assistant, Start, 3);
        _store.SaveRun(Run(chat, Start, new(50, 20, 10)));
        var report = await _store.AgentStatsAsync(agentId, First, Last, Token);
        Assert.Equal(agentId, report.AgentId);
        Assert.Equal(Empty, report.Totals);
        Assert.Empty(report.Channels);
        Assert.Equal(3, report.Daily.Count);
        Assert.All(report.Daily, day => Assert.Equal(Empty, day.Totals));
    }

    [Fact]
    public async Task ForeignParentReferenceDoesNotSuppressOrExposeTheAgentsRequests()
    {
        var external = Chat(Start, agent: "other");
        var message = Append(external, Role.Assistant, Start, 3);
        var local = ChatSpec.Create("main", Secret) with { ParentChatId = external.Id };
        _store.SaveChat(local);
        _store.Append(local.Id, message with { ToolCalls = [message.ToolCalls![0]] });
        var report = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(1, report.Totals.AssistantMessages);
        Assert.Equal(1, report.Totals.ToolCalls);
        var daily = await _store.OverallAgentActivityAsync(First, First, Token);
        Assert.Equal(4, Assert.Single(daily).ToolCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankAgentNeverEnablesAnAllAgentView(string? agentId)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _store.AgentStatsAsync(agentId!, First, Last, Token));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(365)]
    [InlineData(10000)]
    public async Task InvalidRangesAreRejectedByEitherQuery(int offset)
    {
        var end = First.AddDays(offset);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.AgentStatsAsync("main", First, end, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.OverallAgentActivityAsync(First, end, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CalendarEdgesAreInclusiveAndNeverRequireComputingTheFollowingDay(bool upper)
    {
        var time = upper ? DateTimeOffset.MaxValue : DateTimeOffset.MinValue;
        var date = upper ? DateOnly.MaxValue : DateOnly.MinValue;
        var chat = Chat(time);
        Append(chat, Role.User, time);
        _store.SaveRun(Run(chat, time, new(1)));
        var report = await _store.AgentStatsAsync("main", date, date, Token);
        Assert.Equal(Empty with { Chats = 1, ActiveSessions = 1, UserMessages = 1, InputTokens = 1,
            ModelCalls = 1 }, report.Totals);
        Assert.Equal(date, Assert.Single(report.Daily).Date);
        var overall = await _store.OverallAgentActivityAsync(date, date, Token);
        Assert.Equal(new AgentActivityDay(date, 1, 0), Assert.Single(overall));
    }

    [Fact]
    public async Task AnEmptyYearHasContiguousCalendarDaysAndNoFabricatedCacheRate()
    {
        Assert.Equal(365, PawStore.AgentStatsMaxDays);
        var start = DateOnly.MaxValue.AddDays(1 - PawStore.AgentStatsMaxDays);
        var report = await _store.AgentStatsAsync("main", start, DateOnly.MaxValue, Token);
        var overall = await _store.OverallAgentActivityAsync(start, DateOnly.MaxValue, Token);
        Assert.Equal(Empty, report.Totals);
        Assert.Null(report.Totals.CacheHitRate);
        Assert.Empty(report.Channels);
        Assert.Equal(365, report.Daily.Count);
        Assert.Equal(365, overall.Count);
        for (int i = 0; i < 365; i++)
        {
            Assert.Equal(new AgentStatsDay(start.AddDays(i), Empty), report.Daily[i]);
            Assert.Equal(new AgentActivityDay(start.AddDays(i), 0, 0), overall[i]);
        }
    }

    [Fact]
    public async Task CancellationWhileAWriterHasTheStoreLockDoesNotInterruptThatWriter()
    {
        var chat = Chat(Start);
        var deadline = TimeSpan.FromSeconds(15);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var replacement = new HeldMessage(started, release, deadline);
        var writer = Task.Run(() => _store.ReplaceHistory(chat.Id, replacement), Token);
        try
        {
            await started.Task.WaitAsync(deadline, Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var report = _store.AgentStatsAsync("main", First, Last, cancel.Token);
            var activity = _store.OverallAgentActivityAsync(First, Last, cancel.Token);
            await cancel.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => report.WaitAsync(deadline, Token));
            Assert.Equal(cancel.Token, error.CancellationToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activity.WaitAsync(deadline, Token));
            Assert.False(writer.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.AgentStatsAsync("main", First, Last, cancel.Token));
        }
        finally
        {
            release.Set();
            await writer.WaitAsync(deadline, Token);
        }
        var result = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(1, result.Totals.UserMessages);
    }

    private sealed class HeldMessage(TaskCompletionSource started, ManualResetEventSlim release, TimeSpan deadline)
        : IReadOnlyList<ChatMessage>
    {
        public int Count => 1;
        public ChatMessage this[int index] => index == 0 ? new(Role.User, Secret) { CreatedAt = Start }
            : throw new ArgumentOutOfRangeException(nameof(index));
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public IEnumerator<ChatMessage> GetEnumerator()
        {
            started.TrySetResult();
            if (!release.Wait(deadline, Token)) throw new TimeoutException();
            yield return this[0];
        }
    }
}
