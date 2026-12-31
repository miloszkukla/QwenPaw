using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class StreamCancellationTests
{
    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task CancellationDuringBodyReadReleasesTheStream(string contentType)
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var selected = (await connection.DiscoverResourcesAsync())[0];
        var stream = new HangingStream();
        var body = new StreamContent(stream);
        body.Headers.ContentType = new(contentType);
        peer.RawContent = method => method == "resources/read" ? body : null;
        using var source = new CancellationTokenSource();
        var task = connection.ReadResourceAsync(selected, source.Token);
        await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(10)));
        await stream.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        peer.RawContent = null;
        Assert.NotEmpty(await connection.ReadResourceAsync(selected));
    }

    private sealed class HangingStream : Stream
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Waiting.TrySetResult();
            await Released.Task.WaitAsync(cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            Released.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
