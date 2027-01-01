using System.Diagnostics;

namespace QwenPaw.ScreenCapture.Tests;

[Collection("Capture gate")]
public class ServiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ScreenCaptureService Fixture(Func<CancellationToken, ScreenPixels> read, TimeSpan? timeout = null) =>
        new(new ScreenSource(ScreenCaptureScope.VirtualDesktop, read), timeout ?? TimeSpan.FromSeconds(10));

    [Fact]
    public async Task ConstructionAndMissingUserGestureNeverAcquirePixels()
    {
        var calls = 0;
        var service = Fixture(_ =>
        {
            Interlocked.Increment(ref calls);
            return new ScreenPixels(1, 1);
        });
        Assert.True(service.IsSupported);
        Assert.Null(service.UnavailableReason);
        Assert.Equal(ScreenCaptureScope.VirtualDesktop, service.Scope);
        Assert.Equal(0, calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CaptureAsync(false, Token));
        Assert.Equal(0, calls);
        using var owner = new CancellationTokenSource();
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CaptureAsync(true, owner.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnsupportedSessionsHaveNoFallbackThatCouldExpandScope()
    {
        var service = new ScreenCaptureService(ScreenSource.Unsupported("No supported display."), TimeSpan.FromSeconds(5));
        Assert.False(service.IsSupported);
        Assert.Equal(ScreenCaptureScope.Unavailable, service.Scope);
        var error = await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.CaptureAsync(true, Token));
        Assert.Equal(service.UnavailableReason, error.Message);
    }

    [Fact]
    public async Task ExplicitCaptureAcquiresOnceAndWipesPixelsBeforeReturning()
    {
        var calls = 0;
        var raw = new ScreenPixels(13, 17);
        raw.Data.AsSpan().Fill(77);
        var service = Fixture(_ =>
        {
            Interlocked.Increment(ref calls);
            return raw;
        });
        using var result = await service.CaptureAsync(true, Token);
        Assert.Equal(1, calls);
        Assert.Equal(13, result.Width);
        Assert.Equal(17, result.Height);
        Assert.All(raw.Data, b => Assert.Equal(0, b));
        using var a = result.OpenPng();
        using var b = result.OpenPng();
        Assert.Equal(result.ByteCount, a.Length);
        Assert.Equal(a.Length, b.Length);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OverlappingRequestsAcrossInstancesAreRejectedWithoutQueueing()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var first = Fixture(token =>
        {
            entered.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5), token))
                throw new TimeoutException("Test failed to resume its fixture.");
            return new ScreenPixels(2, 2);
        });
        var calls = 0;
        var second = Fixture(_ =>
        {
            calls++;
            return new ScreenPixels(1, 1);
        });
        var active = first.CaptureAsync(true, Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.CaptureAsync(true, Token));
            Assert.Equal(0, calls);
        }
        finally
        {
            resume.Set();
        }
        using var completed = await active;
        Assert.Equal(0, calls);
        using var explicitRetry = await second.CaptureAsync(true, Token);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancelledNativeCallDiscardsLatePixelsAndHoldsTheGateUntilItReturns()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var raw = new ScreenPixels(10, 10);
        raw.Data.AsSpan().Fill(198);
        var service = Fixture(_ =>
        {
            entered.SetResult();
            // Model a native call that has already started and cannot be interrupted.
            if (!resume.Wait(TimeSpan.FromSeconds(5), CancellationToken.None))
                throw new TimeoutException("Test failed to resume its fixture.");
            return raw;
        });
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var active = service.CaptureAsync(true, owner.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await owner.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CaptureAsync(true, Token));
            Assert.Equal(198, raw.Data[0]);
        }
        finally
        {
            resume.Set();
        }
        await VerifyReleased();
        Assert.All(raw.Data, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task DeadlineReturnsAnErrorWithoutASecondAcquisition()
    {
        var calls = 0;
        var service = Fixture(token =>
        {
            Interlocked.Increment(ref calls);
            if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("The timeout failed to cancel the worker.");
            token.ThrowIfCancellationRequested();
            return new ScreenPixels(1, 1);
        }, TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<TimeoutException>(() => service.CaptureAsync(true, Token));
        await VerifyReleased();
        Assert.InRange(calls, 0, 1);
    }

    [Fact]
    public async Task MissingNativeBackendProducesAGenericErrorAndReleasesTheSlot()
    {
        var service = Fixture(_ => throw new DllNotFoundException("private installation location"));
        var error = await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.CaptureAsync(true, Token));
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        using var completed = await Fixture(_ => new ScreenPixels(4, 4)).CaptureAsync(true, Token);
        Assert.Equal(4, completed.Width);
    }

    // Only an injected one-pixel fixture is used to check release. This test never constructs
    // the platform service, queries the ambient desktop or changes a process environment.
    private static async Task VerifyReleased()
    {
        var wait = Stopwatch.StartNew();
        var fixture = Fixture(_ => new ScreenPixels(1, 1));
        while (true)
        {
            try
            {
                using var result = await fixture.CaptureAsync(true, Token);
                return;
            }
            catch (InvalidOperationException) when (wait.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(10, Token);
            }
        }
    }
}
