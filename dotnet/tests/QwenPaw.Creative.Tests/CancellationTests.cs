using System.Net;
using static QwenPaw.Creative.Tests.Fixture;
using static QwenPaw.Creative.CreativeProvider;

namespace QwenPaw.Creative.Tests;

public sealed class CancellationTests
{
    private sealed class ChunkStream(int bytes, TaskCompletionSource? stall = null) : MemoryStream
    {
        public override bool CanSeek => false;
        public int Received { get; private set; }
        public bool Closed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (stall != null)
            {
                stall.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            int count = Math.Min(bytes - Received, Math.Min(1024, buffer.Length));
            buffer.Span[..count].Fill(5);
            Received += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2047, true)]
    [InlineData(2048, true)]
    [InlineData(2049, false)]
    [InlineData(10000000, false)]
    public async Task LengthlessBodiesAreBoundedDuringStreaming(int size, bool accepted)
    {
        var stream = new ChunkStream(size);
        using var content = new StreamContent(stream);
        Assert.Null(content.Headers.ContentLength);
        if (accepted)
            Assert.Equal(size, (await CreativeTransport.ReadAsync(content, 2048, default)).Length);
        else
            await Assert.ThrowsAsync<CreativeException>(() => CreativeTransport.ReadAsync(content, 2048, default));
        Assert.InRange(stream.Received, 0, 3072);
        Assert.True(stream.Closed);
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("headers")]
    [InlineData("delay")]
    [InlineData("poll")]
    [InlineData("download")]
    public async Task CallerCancellationStopsTheCurrentStageWithoutRetrying(string stage)
    {
        using var wire = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ChunkStream(100, entered);
        HttpResponseMessage Stalling(string media)
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new(media);
            return new(HttpStatusCode.OK) { Content = content };
        }
        async Task Pause(CancellationToken token)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        if (stage == "submit")
            wire.Responses.Enqueue(async token => { await Pause(token); return Reply("{}"); });
        else if (stage == "headers")
            wire.Responses.Enqueue(_ => Task.FromResult(Stalling("application/json")));
        else
        {
            wire.Job("PENDING");
            if (stage == "delay")
                wire.Wait = Pause;
            if (stage == "poll")
                wire.Responses.Enqueue(_ => Task.FromResult(Stalling("application/json")));
            if (stage == "download")
            {
                wire.Job("SUCCEEDED", url: Url);
                wire.Files.Enqueue(_ => Task.FromResult(Stalling("video/mp4")));
            }
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = wire.Client(Wan27).TextToVideoAsync(new("prompt"), stop.Token);
        await entered.Task.WaitAsync(stop.Token);
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Single(wire.Api, r => r.Method == HttpMethod.Post);
        Assert.Equal(stage == "download" ? 1 : 0, wire.Downloads.Count);
        if (stage is "headers" or "poll" or "download")
            Assert.True(stream.Closed);
    }

    [Fact]
    public async Task PollingHasAHardRequestBudgetEvenWithAnImmediateClock()
    {
        using var wire = new Fixture();
        var options = new CreativeOptions(Wan27, Variable, TimeoutSeconds: 60, Silent: false);
        for (int i = 0; i <= 12; i++)
            wire.Job("RUNNING");
        var error = await Assert.ThrowsAsync<TimeoutException>(() => wire.Configured(options).TextToVideoAsync(new("prompt")));
        Assert.Contains("polling limit", error.Message);
        Assert.Equal(12, wire.Waits.Count);
        Assert.Equal(13, wire.Api.Count);
        Assert.Empty(wire.Downloads);
    }

    [Fact]
    public async Task AmbiguousTransportTimeoutNeverReplaysThePaidPost()
    {
        using var wire = new Fixture();
        wire.Responses.Enqueue(_ => throw new TaskCanceledException("private credential"));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => wire.Client(GptImage2).GenerateAsync(new("prompt")));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Contains("may still be running", error.Message);
        Assert.Single(wire.Api);
    }

    [Fact]
    public void AlreadyCancelledRequestsDoNotResolveCredentials()
    {
        using var wire = new Fixture();
        var image = wire.Client(QwenImage);
        var video = wire.Client(Wan27);
        Assert.Throws<OperationCanceledException>(() => { _ = image.GenerateAsync(new("x"), new(true)); });
        Assert.Throws<OperationCanceledException>(() => { _ = video.TextToVideoAsync(new("x"), new(true)); });
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }
}
