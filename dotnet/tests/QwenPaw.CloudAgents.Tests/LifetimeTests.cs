using System.Text;
using Xunit;
using static QwenPaw.CloudAgents.Tests.CloudFixture;

namespace QwenPaw.CloudAgents.Tests;

public sealed class LifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AlreadyCancelledTokenNeverAsksForApprovalOrStartsIo()
    {
        using var f = new CloudFixture();
        var token = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Invoke(token: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.DiscoverAsync(Alias, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.BrowseHubAsync(token));
        Assert.Empty(f.Approvals);
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedPendingApprovalCannotRunEvenIfOwnerApprovesLater(bool dispose)
    {
        using var f = new CloudFixture();
        using var cts = new CancellationTokenSource();
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken prompt = default;
        var pending = f.Client.InvokeAsync(Chat, new(Alias, "query"), (_, token) =>
        {
            prompt = token;
            return delayed.Task;
        }, cancellationToken: cts.Token);
        Assert.True(prompt.CanBeCanceled);
        await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke());
        Assert.Empty(f.Approvals);
        if (dispose) f.Client.Dispose();
        else cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        Assert.True(prompt.IsCancellationRequested);
        delayed.SetResult(true);
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
        if (!dispose) Assert.Equal("hello", (await f.Invoke()).ResponseText);
    }

    [Fact]
    public async Task FailingApprovalCancellationHandlerDoesNotLeakDetailsOrPreventRevocation()
    {
        using var f = new CloudFixture();
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = f.Client.InvokeAsync(Chat, new(Alias, "query"), (_, token) =>
        {
            token.Register(() => throw new InvalidOperationException(Key));
            return delayed.Task;
        });
        f.Client.Dispose();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        Assert.DoesNotContain(Key, error.ToString());
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
    }

    [Fact]
    public async Task CancellationDuringDiscoveryStopsBeforeCredentialLookup()
    {
        using var f = new CloudFixture();
        using var cts = new CancellationTokenSource();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Public.Reply = async (_, token) =>
        {
            called.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(new { name = "never" });
        };
        var pending = f.Invoke(token: cts.Token);
        await called.Task.WaitAsync(Limit);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        Assert.Equal("not_connected", Assert.Single(f.Client.List()).Status);
        Assert.Empty(f.Reads);
        Assert.Empty(f.Private.Requests);
    }

    [Fact]
    public async Task LateUncooperativeHeaderResponseIsDisposedAndNeverDelivered()
    {
        using var f = new CloudFixture();
        using var cts = new CancellationTokenSource();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Private.Reply = (_, _) =>
        {
            called.SetResult();
            return stalled.Task;
        };
        var pending = f.Invoke(token: cts.Token);
        await called.Task.WaitAsync(Limit);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        using var stream = new HangingStream(Data(Message("late")));
        stalled.SetResult(StreamResponse(stream));
        await stream.Closed.Task.WaitAsync(Limit);
        Assert.Empty(f.Updates);
        Assert.Single(f.Private.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncrementalProgressArrivesBeforeEofAndStreamIsRevokedImmediately(bool dispose)
    {
        using var f = new CloudFixture();
        using var cts = new CancellationTokenSource();
        using var stream = new HangingStream(Data(Message("partial", "undelivered")));
        f.Private.Reply = (_, _) => Task.FromResult(StreamResponse(stream));
        var pending = f.Invoke(token: cts.Token);
        await stream.Blocked.Task.WaitAsync(Limit);
        Assert.False(pending.IsCompleted);
        Assert.Equal("partial", Assert.Single(f.Updates).Text);
        if (dispose) f.Client.Dispose();
        else cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit));
        await stream.Closed.Task.WaitAsync(Limit);
        Assert.Single(f.Private.Requests);
        if (!dispose)
            await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke(context: "undelivered"));
    }

    [Fact]
    public async Task DeadlineIncludesResponseBodyAndDoesNotTriggerAnyReplay()
    {
        using var f = new CloudFixture(Gateway with { TimeoutSeconds = 1 });
        using var stream = new HangingStream("{");
        f.Private.Reply = (_, _) => Task.FromResult(StreamResponse(stream, "application/json"));
        var pending = f.Invoke();
        await stream.Blocked.Task.WaitAsync(Limit);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(Limit));
        Assert.Contains("deadline", error.Message);
        await stream.Closed.Task.WaitAsync(Limit);
        Assert.Single(f.Private.Requests);
        Assert.Empty(f.Updates);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task ChunkedResponsesCannotBypassActualWireByteLimit(string mime)
    {
        using var f = new CloudFixture();
        string data = mime == "application/json"
            ? new string(' ', CloudWire.ReplyBytes + 1)
            : string.Concat(Enumerable.Repeat(":" + new string('x', 8190) + "\n", 257));
        using var stream = new HangingStream(data);
        f.Private.Reply = (_, _) => Task.FromResult(StreamResponse(stream, mime));
        var error = await Assert.ThrowsAsync<CloudAgentException>(() => f.Invoke().WaitAsync(Limit));
        Assert.Contains("limit", error.Message);
        Assert.False(stream.Blocked.Task.IsCompleted);
        Assert.True(stream.Closed.Task.IsCompleted);
        Assert.Single(f.Private.Requests);
    }

    private sealed class HangingStream(string prefix) : Stream
    {
        private readonly MemoryStream _source = new(Encoding.UTF8.GetBytes(prefix));
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int read = _source.Read(buffer.Span);
            if (read != 0) return read;
            Blocked.TrySetResult();
            await Closed.Task;
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _source.Dispose();
                Closed.TrySetResult();
            }
            base.Dispose(disposing);
        }
    }
}