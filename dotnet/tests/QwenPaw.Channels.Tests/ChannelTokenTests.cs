namespace QwenPaw.Channels.Tests;

public sealed class ChannelTokenTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public async Task SingleAcquisitionAcrossConcurrentCallsAndEarlyRefreshAfterExpiryMargin()
    {
        var clock = new Clock();
        var cache = new ChannelToken(clock);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<(string, int)> Acquire(CancellationToken token)
        {
            int id = Interlocked.Increment(ref calls);
            await ready.Task.WaitAsync(token);
            return ($"token-{id}", 100);
        }

        var requests = Enumerable.Range(0, 10).Select(_ => cache.GetAsync(Acquire, CancellationToken.None)).ToArray();
        using var stop = new CancellationTokenSource();
        var cancelled = cache.GetAsync(Acquire, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        ready.SetResult();
        Assert.All(await Task.WhenAll(requests), value => Assert.Equal("token-1", value));
        Assert.Equal(1, calls);

        clock.Seconds = 89;
        Assert.Equal("token-1", await cache.GetAsync(Acquire, CancellationToken.None));
        clock.Seconds = 90;
        Assert.Equal("token-2", await cache.GetAsync(Acquire, CancellationToken.None));
        cache.Invalidate();
        Assert.Equal("token-3", await cache.GetAsync(Acquire, CancellationToken.None));
    }

    [Fact]
    public async Task FailedAcquisitionNeverPoisonsCacheOrExposesContent()
    {
        var cache = new ChannelToken();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            cache.GetAsync(_ => Task.FromResult(("invalid\r\nvalue", 600)), CancellationToken.None));
        Assert.DoesNotContain("invalid\r\nvalue", error.ToString());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            cache.GetAsync(_ => Task.FromResult(("expired", 0)), CancellationToken.None));
        Assert.Equal("new", await cache.GetAsync(_ => Task.FromResult(("new", 600)), CancellationToken.None));
    }
}
