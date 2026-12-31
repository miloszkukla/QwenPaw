using System.Runtime.CompilerServices;
using System.Threading.Channels;
using QwenPaw.Media;
using QwenPaw.Telephony;

namespace QwenPaw.Speech.Tests;

public sealed class SpeechSegmentTests
{
    private static readonly SipSpeechOptions Options = new(new WhisperOptions(Environment.ProcessPath!, Environment.ProcessPath!),
        Environment.ProcessPath!, SilenceMilliseconds: 100);
    private static readonly SipCall Call = new("id", "from", "to");
    private const int Frame = 160;

    private static short[] Frames(int count, short sample = 0) => Enumerable.Repeat(sample, count * Frame).ToArray();

    private static async Task<short[][]> CaptureAsync(short[] samples, int block = Frame, SipSpeechOptions? options = null)
    {
        var queue = Channel.CreateUnbounded<ReadOnlyMemory<short>>();
        var source = samples.Chunk(block).Select(chunk => (ReadOnlyMemory<short>)chunk).ToAsyncEnumerable();
        await new SpeechSegments(options ?? Options).CaptureAsync(source, queue.Writer, default);
        return await queue.Reader.ReadAllAsync().Select(x => x.ToArray()).ToArrayAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SilenceNoiseAndShortClicksNeverInterruptOrTriggerWhisper(int clicks)
    {
        var data = Enumerable.Range(0, 40).SelectMany(_ => Frames(clicks, short.MaxValue).Concat(Frames(3, 499)));
        Assert.Empty(await CaptureAsync(data.ToArray()));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ConfirmedOnsetCanInterruptBeforeThereIsEnoughSpeechForRecognition(int frames)
    {
        var result = await CaptureAsync([.. Frames(frames, short.MinValue), .. Frames(12)]);
        Assert.Empty(Assert.Single(result));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(137)]
    [InlineData(160)]
    [InlineData(321)]
    [InlineData(8000)]
    public async Task ArbitraryPacketBoundariesPreservePrerollAndTheExactActiveSamples(int block)
    {
        short[] beginning = Enumerable.Range(1, 12).SelectMany(i => Frames(1, (short)i)).ToArray();
        short[] phrase = [.. Frames(3, 500), .. Frames(4), .. Frames(3, -500)];
        short[] samples = [.. beginning, .. phrase, .. Frames(12)];
        var result = await CaptureAsync(samples, block);
        Assert.Equal(2, result.Length);
        Assert.Empty(result[0]);
        Assert.Equal([.. beginning[^(5 * Frame)..], .. phrase, .. Frames(5)], result[1]);
    }

    [Fact]
    public async Task EndOfInputFlushesAndPadsOnlyTheLastPartialFrame()
    {
        short[] samples = [.. Frames(6, short.MinValue), 51, 52, 53];
        var result = await CaptureAsync(samples, 15);
        Assert.Equal(2, result.Length);
        Assert.Empty(result[0]);
        Assert.Equal(7 * Frame, result[1].Length);
        Assert.Equal(samples, result[1][..samples.Length]);
        Assert.All(result[1][samples.Length..], sample => Assert.Equal(0, sample));
    }

    [Fact]
    public async Task SeparatedPhrasesHaveIndependentInterruptsAndTruncatedSilence()
    {
        var result = await CaptureAsync([.. Frames(10, -1000), .. Frames(30), .. Frames(8, 2000)],
            options: Options with { SilenceMilliseconds = 600 });
        Assert.Equal(4, result.Length);
        Assert.Empty(result[0]);
        Assert.Equal([.. Frames(10, -1000), .. Frames(10)], result[1]);
        Assert.Empty(result[2]);
        Assert.Equal(Frames(8, 2000), result[3]);
    }

    [Fact]
    public async Task LongContinuousSpeechSplitsAtTheBoundWithoutDuplicatingOrLosingSamples()
    {
        var samples = Enumerable.Range(0, 106 * Frame).Select(i => (short)(600 + i)).ToArray();
        var result = await CaptureAsync(samples, 5000, Options with { MaxUtteranceSeconds = 1 });
        Assert.Equal([0, 8000, 0, 8000, 0, 6 * Frame], result.Select(x => x.Length));
        Assert.Equal(samples, result.SelectMany(x => x));
    }

    [Fact]
    public async Task ABlockedGatewayReadEndsAnUtteranceWithoutClosingTheStream()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var input = Channel.CreateUnbounded<ReadOnlyMemory<short>>();
        var output = Channel.CreateBounded<ReadOnlyMemory<short>>(2);
        var capture = new SpeechSegments(Options).CaptureAsync(input.Reader.ReadAllAsync(), output.Writer, limit.Token);
        foreach (short sample in new short[] { 777, 888 })
        {
            await input.Writer.WriteAsync(Frames(8, sample), limit.Token);
            Assert.True((await output.Reader.ReadAsync(limit.Token)).IsEmpty);
            Assert.Equal(Frames(8, sample), (await output.Reader.ReadAsync(limit.Token)).ToArray());
            Assert.False(capture.IsCompleted);
        }
        input.Writer.Complete();
        await capture.WaitAsync(limit.Token);
        await output.Reader.Completion.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task BoundedQueueBackpressureRespondsToCancellation()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var output = Channel.CreateBounded<ReadOnlyMemory<short>>(1);
        ReadOnlyMemory<short>[] input = [Frames(8, 1000), Frames(6)];
        var capture = new SpeechSegments(Options).CaptureAsync(input.ToAsyncEnumerable(), output.Writer, stop.Token);
        Assert.True(await output.Reader.WaitToReadAsync(stop.Token));
        Assert.False(capture.IsCompleted);
        stop.Cancel();
        await capture.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(output.Reader.TryRead(out var first));
        Assert.True(first.IsEmpty);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => output.Reader.Completion);
    }

    [Fact]
    public async Task ReleasingTheRecognitionIteratorCancelsTheOutstandingGatewayRead()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ReadOnlyMemory<short>> Live([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                yield return Frames(3, 1100);
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                disposed.TrySetResult();
            }
        }
        var adapter = new LocalSipSpeech(Options);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var value in adapter.RecognizeAsync(Call, Live(), limit.Token))
        {
            Assert.Equal("", value);
            break;
        }
        await disposed.Task.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task GatewayIgnoringCancellationCannotPreventCallShutdown()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ReadOnlyMemory<short>> Stalled()
        {
            try
            {
                started.TrySetResult();
                await release.Task;
                yield return Frames(12, 1500);
            }
            finally
            {
                finished.TrySetResult();
            }
        }
        using var stop = new CancellationTokenSource();
        var adapter = new LocalSipSpeech(Options);
        var pending = adapter.RecognizeAsync(Call, Stalled(), stop.Token).ToArrayAsync().AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.TrySetResult();
        }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancellationWhileWaitingForTheFirstPacketPropagatesToTheReader()
    {
        var adapter = new LocalSipSpeech(Options);
        var input = Channel.CreateUnbounded<ReadOnlyMemory<short>>();
        using var stop = new CancellationTokenSource();
        var transcript = adapter.RecognizeAsync(Call, input.Reader.ReadAllAsync(), stop.Token).ToArrayAsync().AsTask();
        Assert.False(transcript.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcript.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
