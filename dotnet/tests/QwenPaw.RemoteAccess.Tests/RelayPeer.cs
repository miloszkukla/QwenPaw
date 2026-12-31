using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.RemoteAccess.Tests;

internal sealed record RelayReply(JsonElement Header, byte[] Payload)
{
    internal string Type => Header.GetProperty("type").GetString()!;
    internal string? Stream => Header.TryGetProperty("stream_id", out var item) ? item.GetString() : null;
    internal JsonElement Metadata => Header.GetProperty("metadata");
}

internal sealed class RelayPeer : WebSocket, IAsyncDisposable
{
    private readonly Channel<(WebSocketMessageType Type, byte[] Bytes)> _in = Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
    private readonly Channel<RelayReply> _out = Channel.CreateUnbounded<RelayReply>();
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(
        TestContext.Current.CancellationToken);
    private WebSocketMessageType _type;
    private ReadOnlyMemory<byte> _part;
    private int _writing;
    internal bool Stall { get; set; }
    internal Task Running { get; private set; } = Task.CompletedTask;
    internal CancellationToken Token => _stop.Token;

    internal async Task StartAsync(
        Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<RemoteChatResponse?>>? handler = null,
        RelayLimits? limits = null)
    {
        _stop.CancelAfter(TimeSpan.FromSeconds(10));
        handler ??= (_, _, _) => ValueTask.FromResult<RemoteChatResponse?>(null);
        Running = limits == null ? RelayTransport.RunAsync(this, handler, Token)
            : RelayTransport.RunAsync(this, handler, Token, limits);
        var hello = await ExpectAsync("hello");
        Assert.Equal(0, hello.Metadata.GetProperty("runs").GetArrayLength());
        Assert.Equal(0, hello.Metadata.GetProperty("finished").GetArrayLength());
    }

    internal void Raw(byte[] bytes, WebSocketMessageType type = WebSocketMessageType.Binary) =>
        _in.Writer.TryWrite((type, bytes));

    internal void Frame(object header, byte[]? body = null)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(header);
        byte[] bytes = new byte[4 + json.Length + (body?.Length ?? 0)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, json.Length);
        json.CopyTo(bytes, 4);
        body?.CopyTo(bytes, 4 + json.Length);
        Raw(bytes);
    }

    internal void Open(string stream, string? id = null, string operation = "console.request", int schema = 1) =>
        Frame(new
        {
            v = 1,
            type = "open",
            stream_id = stream,
            request_id = id ?? stream,
            metadata = new { operation_id = operation, schema_version = schema }
        });

    internal void Push(string type, string stream, byte[]? body = null) =>
        Frame(new { type, stream_id = stream, v = 1 }, body);

    internal void Request(string stream)
    {
        Open(stream);
        Push("end", stream);
    }

    internal void Ping() => Frame(new { type = "ping", v = 1 });

    internal ValueTask<RelayReply> NextAsync() => _out.Reader.ReadAsync(Token);

    internal async Task<RelayReply> ExpectAsync(string type, string? stream = null)
    {
        var reply = await NextAsync();
        Assert.Equal(type, reply.Type);
        Assert.Equal(stream, reply.Stream);
        return reply;
    }

    internal async Task ErrorAsync(string stream, string code)
    {
        var error = await ExpectAsync("error", stream);
        Assert.Equal(code, error.Metadata.GetProperty("code").GetString());
        Assert.Single(error.Metadata.EnumerateObject());
        Assert.Empty(error.Payload);
    }

    internal async Task FinishAsync()
    {
        _in.Writer.TryComplete();
        await Running.WaitAsync(Token);
        Assert.False(_out.Reader.TryPeek(out _));
    }

    internal Task CancelAsync() => _stop.CancelAsync();

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_part.IsEmpty)
        {
            if (!await _in.Reader.WaitToReadAsync(cancellationToken))
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            var (type, bytes) = await _in.Reader.ReadAsync(cancellationToken);
            _part = bytes;
            _type = type;
        }
        int count = Math.Min(Math.Min(_part.Length, buffer.Count), 73);
        _part[..count].CopyTo(buffer.AsMemory());
        _part = _part[count..];
        return new WebSocketReceiveResult(count, _type, _part.IsEmpty);
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        Assert.Equal(0, Interlocked.Exchange(ref _writing, 1));
        try
        {
            await Task.Yield();
            if (Stall)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            Assert.Equal(WebSocketMessageType.Binary, type);
            Assert.True(endOfMessage);
            byte[] wire = buffer.ToArray();
            int length = BinaryPrimitives.ReadInt32BigEndian(wire);
            Assert.InRange(length, 1, 65536);
            var header = JsonSerializer.Deserialize<JsonElement>(wire.AsSpan(4, length));
            Assert.Equal(1, header.GetProperty("v").GetInt32());
            Assert.True(wire.Length - length - 4 <= 65536);
            _out.Writer.TryWrite(new RelayReply(header, wire[(4 + length)..]));
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
        }
    }

    public override WebSocketState State => WebSocketState.Open;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override void Abort() => _in.Writer.TryComplete();
    public override void Dispose() => Abort();

    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
        Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
        Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
        Dispose();
    }
}
