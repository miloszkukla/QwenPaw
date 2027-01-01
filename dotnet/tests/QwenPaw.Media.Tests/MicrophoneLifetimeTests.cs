namespace QwenPaw.Media.Tests;

public sealed partial class MicrophoneTests
{
    [Theory]
    [InlineData(0, 1000)]
    [InlineData(624, 1000)]
    [InlineData(-1, 1000)]
    [InlineData(120 * TimeSpan.TicksPerSecond + 1, 1000)]
    [InlineData(TimeSpan.TicksPerSecond, -1)]
    [InlineData(TimeSpan.TicksPerSecond, 45)]
    [InlineData(TimeSpan.TicksPerSecond, MicrophoneRecorder.MaximumBytes + 1)]
    public async Task InvalidLimitsRejectBeforeCreatingAnyDevice(long ticks, int bytes)
    {
        int calls = 0;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MicrophoneRecorder.StartCoreAsync(() =>
        {
            calls++;
            return new Device();
        }, maxDuration: TimeSpan.FromTicks(ticks), maxBytes: bytes));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PreCancellationNeverInitializesAudio()
    {
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MicrophoneRecorder.StartCoreAsync(() =>
        {
            calls++;
            return new Device();
        }, new CancellationToken(canceled: true)));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringAcquisitionReleasesEvenPartiallyStartedDevice(bool duringStart)
    {
        using var source = new CancellationTokenSource();
        var device = new Device(start: source.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MicrophoneRecorder.StartCoreAsync(() =>
        {
            if (!duringStart) source.Cancel();
            return device;
        }, source.Token));
        Assert.Equal(duringStart ? 1 : 0, device.Starts);
        Assert.Equal(0, device.Reads);
        Assert.Equal(1, device.Closes);
    }

    [Theory]
    [InlineData("external")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public async Task CancellingCapturedAudioNeverReturnsPartialWave(string path)
    {
        using var source = new CancellationTokenSource();
        var device = Blocks([13, -9, 55]);
        await using var recording = await Open(device, source.Token);
        await device.Idle;
        Assert.True(recording.Duration > TimeSpan.Zero);

        if (path == "external") source.Cancel();
        else if (path == "cancel") recording.Cancel();
        else await recording.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recording.Completion.WaitAsync(Timeout));
        Assert.True(recording.Completion.IsCanceled);
        Assert.Same(recording.Completion, recording.StopAsync());
        recording.Cancel();
        await recording.DisposeAsync();
        Assert.Equal(1, device.Closes);
        Assert.All(device.Scratch!, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public async Task StopWaitsForReleaseAndCancellationCanStillDiscardDuringClose()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var device = new Device((samples, index) => index == 0 ? 1 : 0, close: () =>
        {
            closing.SetResult();
            if (!release.Wait(Timeout)) throw new TimeoutException();
        });
        await using var recording = await Open(device);
        await device.Idle;
        var stopping = recording.StopAsync();
        try
        {
            await closing.Task.WaitAsync(Timeout);
            Assert.False(stopping.IsCompleted);
            Assert.Same(stopping, recording.StopAsync());
            recording.Cancel();
        }
        finally { release.Set(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(Timeout));
        Assert.Equal(1, device.Closes);
    }

    [Fact]
    public async Task EmptyStopDoesNotProduceAHeaderOnlyWave()
    {
        var device = Blocks();
        await using var recording = await Open(device);
        await device.Idle;
        var error = await Assert.ThrowsAsync<MediaException>(() => recording.StopAsync().WaitAsync(Timeout));
        Assert.Contains("No microphone samples", error.Message);
        Assert.Equal(TimeSpan.Zero, recording.Duration);
        Assert.Equal(1, device.Closes);
    }

    [Fact]
    public async Task DeviceThatStopsDeliveringFramesFailsWithoutPublishingBufferedSpeech()
    {
        var clock = new Clock();
        var device = new Device((samples, index) =>
        {
            if (index == 0)
            {
                samples[0] = 123;
                return 1;
            }
            clock.Advance(TimeSpan.FromSeconds(5));
            return 0;
        });
        await using var recording = await Open(device, clock: clock);
        var failure = await Assert.ThrowsAsync<MediaException>(() => recording.Completion.WaitAsync(Timeout));
        Assert.Contains("stopped delivering audio", failure.Message);
        Assert.Equal(1, device.Closes);
        Assert.All(device.Scratch!, sample => Assert.Equal(0, sample));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(321)]
    [InlineData(int.MaxValue)]
    public async Task InvalidNativeFrameCountsFailClosed(int result)
    {
        var device = new Device((_, _) => result);
        await using var recording = await Open(device);
        var failure = await Assert.ThrowsAsync<MediaException>(() => recording.Completion.WaitAsync(Timeout));
        Assert.Contains("invalid audio block", failure.Message);
        Assert.Equal(1, device.Closes);
    }

    [Theory]
    [InlineData("library", "library")]
    [InlineData("access", "microphone access")]
    [InlineData("start", "recording failed")]
    [InlineData("read", "recording failed")]
    [InlineData("close", "recording failed")]
    public async Task FailuresDoNotExposeDriverDiagnosticsOrPublishPartialAudio(string stage, string expected)
    {
        const string privateDetail = "fixture-driver-diagnostic";
        var device = new Device((samples, index) =>
        {
            if (stage == "read" && index > 0) throw new IOException(privateDetail);
            samples[0] = 222;
            return 1;
        }, start: () =>
        {
            if (stage == "access") throw new UnauthorizedAccessException(privateDetail);
            if (stage == "start") throw new InvalidOperationException(privateDetail);
        }, close: () =>
        {
            if (stage == "close") throw new IOException(privateDetail);
        });

        var failure = await Assert.ThrowsAsync<MediaException>(async () =>
        {
            await using var recording = await MicrophoneRecorder.StartCoreAsync(
                () => stage == "library" ? throw new DllNotFoundException(privateDetail) : device, maxBytes: 48);
            await recording.Completion.WaitAsync(Timeout);
        });
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain(privateDetail, failure.ToString());
        Assert.Equal(stage == "library" ? 0 : 1, device.Closes);
        if (device.Scratch != null) Assert.All(device.Scratch, sample => Assert.Equal(0, sample));
    }
}
