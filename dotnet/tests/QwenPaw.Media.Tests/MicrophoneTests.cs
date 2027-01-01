using System.Buffers.Binary;
using System.Text;
using static QwenPaw.Media.IMicrophoneDevice;

namespace QwenPaw.Media.Tests;

public sealed partial class MicrophoneTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }

    private sealed class Device(Func<short[], int, int>? read = null, Action? start = null,
        Action? close = null) : IMicrophoneDevice
    {
        private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Idle => _idle.Task.WaitAsync(Timeout);
        public int Starts { get; private set; }
        public int Reads { get; private set; }
        public int Closes { get; private set; }
        public short[]? Scratch { get; private set; }

        public void Start(CancellationToken cancellationToken)
        {
            Starts++;
            start?.Invoke();
        }

        public int Read(short[] samples)
        {
            Scratch = samples;
            int frames = read?.Invoke(samples, Reads++) ?? 0;
            if (frames == 0) _idle.TrySetResult();
            return frames;
        }

        public void Dispose()
        {
            Closes++;
            close?.Invoke();
        }
    }

    private static Task<MicrophoneRecorder> Open(Device device, CancellationToken token = default,
        TimeSpan? duration = null, int bytes = MicrophoneRecorder.MaximumBytes, TimeProvider? clock = null) =>
        MicrophoneRecorder.StartCoreAsync(() => device, token, duration, bytes, clock ?? new Clock());

    private static Device Blocks(params short[][] blocks) => new((buffer, index) =>
    {
        if (index >= blocks.Length) return 0;
        blocks[index].CopyTo(buffer, 0);
        return blocks[index].Length;
    });

    private static void VerifyHeader(byte[] wav, int frames)
    {
        Assert.Equal(44 + frames * sizeof(short), wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal("WAVEfmt ", Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(16)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(16_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(32_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(32)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(frames * sizeof(short), BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    [Fact]
    public async Task StopPreservesOrderSignedSamplesAndHeaderAndClosesBeforeCompletion()
    {
        var device = Blocks([short.MinValue, -1, 0], [1, short.MaxValue, 16384]);
        await using IMicrophoneRecording recording = await Open(device);
        await device.Idle;
        Assert.False(recording.Completion.IsCompleted);
        Assert.Equal(TimeSpan.FromTicks(6 * 625), recording.Duration);
        var stop = recording.StopAsync();
        Assert.Same(recording.Completion, stop);
        var wav = await stop.WaitAsync(Timeout);
        Assert.Equal(1, device.Starts);
        Assert.Equal(1, device.Closes);
        Assert.All(device.Scratch!, sample => Assert.Equal(0, sample));
        VerifyHeader(wav, 6);
        Assert.Equal(new byte[] { 0, 128, 255, 255, 0, 0, 1, 0, 255, 127, 0, 64 }, wav[44..]);
        Assert.Same(wav, await recording.StopAsync());
        await recording.DisposeAsync();
        Assert.Equal(1, device.Closes);
    }

    [Fact]
    public async Task CapturedWaveUsesTheTranscribersByteOverloadOnlyWhenRequested()
    {
        byte[]? sent = null;
        using var service = new ServiceFixture(async (request, token) =>
        {
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, part => part.Headers.ContentDisposition!.FileName != null);
            Assert.Equal("audio/wav", file.Headers.ContentType!.MediaType);
            sent = await file.ReadAsByteArrayAsync(token);
            return ServiceFixture.Json("""{"text":"Synthetic transcript"}""");
        });
        var client = new TranscriptionClient(new TranscriptionOptions(ServiceFixture.Root, "synthetic"), service.Transport);
        var device = Blocks([1, 2, 3, 4]);
        await using var recording = await Open(device, bytes: 52);
        var wav = await recording.Completion.WaitAsync(Timeout);
        Assert.Equal(1, device.Closes);
        Assert.Equal(0, service.Requests);
        Assert.Equal("Synthetic transcript", await client.TranscribeWavAsync(wav));
        Assert.Equal(1, service.Requests);
        Assert.Equal(wav, sent);
    }

    [Theory]
    [InlineData(46, 1)]
    [InlineData(47, 1)]
    [InlineData(684, 320)]
    [InlineData(685, 320)]
    [InlineData(686, 321)]
    public async Task ByteLimitIncludesHeaderAndRoundsDownToWholeFrames(int bytes, int frames)
    {
        var device = new Device((samples, _) => samples.Length);
        await using var recording = await Open(device, bytes: bytes);
        var wav = await recording.Completion.WaitAsync(Timeout);
        VerifyHeader(wav, frames);
        Assert.Equal(TimeSpan.FromTicks(625L * frames), recording.Duration);
        Assert.Equal((frames + FramesPerBlock - 1) / FramesPerBlock, device.Reads);
        Assert.Equal(1, device.Closes);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 1)]
    [InlineData(120, 120)]
    public async Task FrameLimitHoldsEvenIfTheDeviceReturnsAudioFasterThanItsClock(int configured, int expected)
    {
        var device = new Device((samples, _) => samples.Length);
        await using var recording = await Open(device, duration: configured == 0 ? null : TimeSpan.FromSeconds(configured));
        var wav = await recording.Completion.WaitAsync(Timeout);
        Assert.Equal(TimeSpan.FromSeconds(expected), recording.Duration);
        VerifyHeader(wav, expected * 16_000);
        Assert.True(wav.Length <= MicrophoneRecorder.MaximumBytes);
        Assert.True(wav.Length <= TranscriptionClient.MaximumAudioBytes);
        Assert.Equal(1, device.Closes);
    }

    [Fact]
    public async Task WallDeadlineAlsoStopsAPartiallyFilledRecording()
    {
        var clock = new Clock();
        var device = new Device((samples, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return samples.Length;
        });
        await using var recording = await Open(device, duration: TimeSpan.FromSeconds(1), clock: clock);
        var wav = await recording.Completion.WaitAsync(Timeout);
        VerifyHeader(wav, 320);
        Assert.Equal(TimeSpan.FromMilliseconds(20), recording.Duration);
        Assert.Equal(1, device.Reads);
        Assert.Equal(1, device.Closes);
    }
}
