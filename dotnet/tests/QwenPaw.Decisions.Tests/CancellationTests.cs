using System.Text;
using System.Text.Json;

namespace QwenPaw.Decisions.Tests;

public sealed class CancellationTests : DecisionFixture
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellationPropagatesAndDoesNotConvertToAScore(bool review)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model
        {
            Handler = async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { stopped.TrySetResult(); }
                return [];
            }
        };
        using var cts = new CancellationTokenSource();
        using var client = new DecisionClient(Enabled with { ReviewTimeoutSeconds = 30 }, model.SendAsync);
        Task work = review ? client.ReviewAsync(Write(), true, cts.Token) : client.SelectAsync(History(), Refs("a"), cts.Token);
        await entered.Task.WaitAsync(Limit);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(Limit));
        await stopped.Task.WaitAsync(Limit);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReviewAsync(Write(), true, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SelectAsync(History(), Refs("a"), cts.Token));
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task ATimeoutFallsBackAndAnUncooperativeCallbackCannotRunTwice()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model
        {
            Handler = async (request, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return Encoding.UTF8.GetBytes(Valid(request).ToJsonString());
            }
        };
        using var client = new DecisionClient(Enabled with { ReviewTimeoutSeconds = 2, CompactionTimeoutSeconds = .1 },
            model.SendAsync);
        try
        {
            var task = client.ReviewAsync(Write(), false);
            await entered.Task.WaitAsync(Limit);
            var review = await task.WaitAsync(Limit);
            Assert.Equal(DecisionStatus.TimedOut, review.Status);
            Assert.True(review.RequiresApproval);
            var pending = await client.SelectAsync(History(), Refs("a")).WaitAsync(Limit);
            Assert.Empty(pending.Previews);
            Assert.Equal(DecisionStatus.TimedOut, pending.Status);
            Assert.Single(model.Requests);
        }
        finally { release.TrySetResult(); }
        var fresh = await client.ReviewAsync(Write(), true);
        Assert.Equal(DecisionStatus.Completed, fresh.Status);
        Assert.True(fresh.RequiresApproval);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ExpiringCompactionLeavesTheSourceIntactAndReviewStillAvailable()
    {
        var model = new Model
        {
            Handler = async (request, token) =>
            {
                if (!request.GetProperty("questions").TryGetProperty("impact", out _))
                    await Task.Delay(Timeout.Infinite, token);
                return Encoding.UTF8.GetBytes(Valid(request).ToJsonString());
            }
        };
        using var client = new DecisionClient(Enabled with { CompactionTimeoutSeconds = .15 }, model.SendAsync);
        var history = History();
        string before = JsonSerializer.Serialize(history);
        var selection = await client.SelectAsync(history, Refs("a")).WaitAsync(Limit);
        Assert.Equal(DecisionStatus.TimedOut, selection.Status);
        Assert.Empty(selection.Previews);
        Assert.Equal(before, JsonSerializer.Serialize(history));
        Assert.Equal(DecisionStatus.Completed, (await client.ReviewAsync(Write(), false)).Status);
    }

    [Fact]
    public async Task DisposalCancelsActiveAndQueuedWorkWithoutLeakingAnApproval()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model
        {
            Handler = async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return [];
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var first = client.SelectAsync(History(), Refs("a"));
        await entered.Task.WaitAsync(Limit);
        var queued = client.ReviewAsync(Write(), false);
        client.Dispose();
        var selection = await first.WaitAsync(Limit);
        Assert.Equal(DecisionStatus.Unavailable, selection.Status);
        Assert.Empty(selection.Previews);
        var review = await queued.WaitAsync(Limit);
        Assert.True(review.RequiresApproval);
        Assert.Equal(DecisionStatus.Unavailable, review.Status);
        Assert.True((await client.ReviewAsync(Write(), false)).RequiresApproval);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task AClientHasOneSlotAcrossReviewAndEvidenceRequests()
    {
        int active = 0, concurrent = 0;
        var model = new Model
        {
            Handler = async (request, token) =>
            {
                if (Interlocked.Increment(ref active) > 1)
                    Interlocked.Increment(ref concurrent);
                try
                {
                    await Task.Delay(4, token);
                    return Encoding.UTF8.GetBytes(Valid(request).ToJsonString());
                }
                finally { Interlocked.Decrement(ref active); }
            }
        };
        using var client = new DecisionClient(Enabled with { ReviewTimeoutSeconds = 30 }, model.SendAsync);
        var reviews = Enumerable.Range(0, 10).Select(_ => client.ReviewAsync(Write(), true)).ToArray();
        var selections = Enumerable.Range(0, 10).Select(_ => client.SelectAsync(History(), Refs("a"))).ToArray();
        Assert.All(await Task.WhenAll(reviews), review => Assert.Equal(DecisionStatus.Completed, review.Status));
        Assert.All(await Task.WhenAll(selections), selection => Assert.Single(selection.Previews));
        Assert.Equal(20, model.Requests.Count);
        Assert.Equal(0, concurrent);
        Assert.Equal(0, active);
    }
}
