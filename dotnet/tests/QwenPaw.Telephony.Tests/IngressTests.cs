using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;

namespace QwenPaw.Telephony.Tests;

public sealed class IngressTests
{
    [Fact]
    public void RejectsLoopbackAsTwiliosPublicAddress() =>
        Assert.Throws<ArgumentException>(() => new TwilioWebhook(new Uri("https://127.0.0.1"), "fixture"));

    [Fact]
    public async Task KestrelUsesOnlyLoopbackAndNeverTrustsForwardedHeaders()
    {
        await using var handler = new SipFixture(start: false);
        var variable = "TEST_INGRESS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString("N"));
        AzureBotChannel channel;
        try
        {
            channel = new AzureBotChannel(new(["sender"], ["service:conversation"]), 3978,
                appIdVariable: variable, appPasswordVariable: variable);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        using var adapter = channel;
        var transport = new MemoryTransport();
        await using var app = adapter.Build(handler, handler.Token, transport);
        await app.StartAsync(handler.Token);
        try
        {
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 3978), transport.EndPoint);
            Assert.Single(app.Urls);
            string local = await transport.PostAsync(IPAddress.Loopback, handler.Token);
            Assert.StartsWith("HTTP/1.1 401", local);
            Assert.DoesNotContain("Server:", local);
            string other = await transport.PostAsync(IPAddress.Parse("192.0.2.1"), handler.Token);
            Assert.StartsWith("HTTP/1.1 403", other);
            Assert.False(handler.Received.Reader.TryRead(out _));
        }
        finally { await app.StopAsync(handler.Token); }
    }

    private sealed record Duplex(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    // DefaultConnectionContext queues cancellation on the thread pool. The in-memory
    // transport can be disposed before that callback runs, so own and drain the signal.
    private sealed class MemoryConnection : DefaultConnectionContext
    {
        private readonly CancellationTokenSource _closed = new();
        private readonly Lock _gate = new();
        private Task? _closing;

        internal MemoryConnection(IDuplexPipe transport, IDuplexPipe application)
            : base(Guid.NewGuid().ToString("N"), transport, application) => ConnectionClosed = _closed.Token;

        public override void Abort(ConnectionAbortedException abortReason)
        {
            lock (_gate) _closing ??= _closed.CancelAsync();
        }

        public override async ValueTask DisposeAsync()
        {
            Task closing;
            lock (_gate) closing = _closing ??= _closed.CancelAsync();
            try { await closing; }
            finally
            {
                _closed.Dispose();
                await base.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DisposingTheInMemoryTransportWaitsForConnectionCancellation()
    {
        var input = new Pipe();
        var output = new Pipe();
        var connection = new MemoryConnection(new Duplex(input.Reader, output.Writer), new Duplex(output.Reader, input.Writer));
        var closed = connection.ConnectionClosed;
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = closed.Register(() => callback.TrySetResult());
        connection.Abort(new ConnectionAbortedException());
        await connection.DisposeAsync();
        Assert.True(closed.IsCancellationRequested);
        Assert.True(callback.Task.IsCompletedSuccessfully);
        connection.Abort(new ConnectionAbortedException());
    }

    private sealed class MemoryTransport : IConnectionListenerFactory, IConnectionListener
    {
        private readonly Channel<ConnectionContext> _connections = Channel.CreateUnbounded<ConnectionContext>();
        public EndPoint EndPoint { get; private set; } = null!;

        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken)
        {
            Assert.Null(EndPoint);
            EndPoint = endpoint;
            return ValueTask.FromResult<IConnectionListener>(this);
        }

        public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken)
        {
            if (await _connections.Reader.WaitToReadAsync(cancellationToken))
                return await _connections.Reader.ReadAsync(cancellationToken);
            return null;
        }

        public ValueTask UnbindAsync(CancellationToken cancellationToken)
        {
            _connections.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal async Task<string> PostAsync(IPAddress from, CancellationToken ct)
        {
            var input = new Pipe();
            var output = new Pipe();
            var connection = new MemoryConnection(new Duplex(input.Reader, output.Writer), new Duplex(output.Reader, input.Writer))
            {
                LocalEndPoint = EndPoint,
                RemoteEndPoint = new IPEndPoint(from, 45000)
            };
            await _connections.Writer.WriteAsync(connection, ct);
            await input.Writer.WriteAsync(Encoding.ASCII.GetBytes("POST /api/messages HTTP/1.1\r\n" +
                "Host: local\r\nConnection: close\r\nX-Forwarded-For: 127.0.0.1\r\nContent-Length: 2\r\n\r\n{}"), ct);
            var result = await output.Reader.ReadAsync(ct);
            string response = Encoding.ASCII.GetString(result.Buffer.ToArray());
            output.Reader.AdvanceTo(result.Buffer.End);
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
            return response;
        }
    }
}
