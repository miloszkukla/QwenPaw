namespace QwenPaw.Mcp;

/// <summary>Cap HTTP and SSE bodies before SDK parsing during a serialized catalog operation.</summary>
internal sealed class McpHttpBoundary : DelegatingHandler
{
    // Allow JSON escaping, base64, protocol envelopes and framing beyond the projected content budget.
    internal const int MaxResponseBytes = 8 * 1024 * 1024;
    private volatile Scope? _active;

    internal IDisposable LimitResponse() => _active = new Scope(this);

    // Keep ownership even when the SDK abandons a response during cancellation
    // or a parsing failure. A late response cannot outlive its original operation.
    private sealed class Scope(McpHttpBoundary owner) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly HashSet<HttpContent> _pending = [];
        private bool _disposed;

        internal void Track(HttpContent content)
        {
            lock (_gate)
            {
                if (_disposed)
                    throw new OperationCanceledException("The MCP operation already ended.");
                _pending.Add(content);
            }
        }

        internal void Forget(HttpContent content)
        {
            lock (_gate) _pending.Remove(content);
        }

        public void Dispose()
        {
            owner._active = null;
            HttpContent[] pending;
            lock (_gate)
            {
                _disposed = true;
                pending = _pending.ToArray();
                _pending.Clear();
            }
            foreach (var content in pending)
                content.Dispose();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var scope = _active;
        var response = await base.SendAsync(request, token).ConfigureAwait(false);
        if (scope == null)
            return response;
        try
        {
            var content = response.Content;
            scope.Track(content);
            if (content.Headers.ContentLength > MaxResponseBytes)
                throw TooLarge();
            var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var guarded = new StreamContent(new LimitedStream(stream, content, scope));
            foreach (var header in content.Headers.NonValidated)
                guarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = guarded;
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static InvalidDataException TooLarge() => new("MCP response exceeds the 8 MiB HTTP transport limit.");

    private sealed class LimitedStream(Stream source, HttpContent owner, Scope scope) : Stream
    {
        private int _remaining = MaxResponseBytes;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int read)
        {
            if (read > _remaining)
            {
                Dispose();
                throw TooLarge();
            }
            _remaining -= read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => Count(source.Read(buffer[..Math.Min(buffer.Length, _remaining + 1)]));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var chunk = buffer[..Math.Min(buffer.Length, _remaining + 1)];
            return Count(await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                scope.Forget(owner);
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
