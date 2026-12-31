using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace QwenPaw.Channels.Tests;

/// <summary>In-memory duplex broker. Split every incoming frame across short reads.</summary>
internal sealed class MqttBroker : Stream
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
    private Memory<byte> _remaining;
    internal bool HasOutput => _outgoing.Reader.TryPeek(out _);
    internal bool Closed { get; private set; }

    internal void Feed(params byte[] bytes) => Assert.True(_incoming.Writer.TryWrite(bytes));
    internal void Disconnect() => _incoming.Writer.TryComplete();

    internal void Deliver(string topic, string text, int qos = 0, byte id = 1, bool duplicate = false) =>
        Deliver(topic, Encoding.UTF8.GetBytes(text), qos, id, duplicate);

    internal void Deliver(string topic, byte[] payload, int qos = 0, byte id = 1, bool duplicate = false)
    {
        byte[] name = Encoding.UTF8.GetBytes(topic);
        byte[] packetId = qos == 0 ? [] : [0, id];
        byte[] body = [0, checked((byte)name.Length), .. name, .. packetId, .. payload];
        byte flags = (byte)(0x30 + qos * 2 + (duplicate ? 8 : 0));
        Assert.InRange(body.Length, 0, 16383);
        if (body.Length >= 128)
            Feed([flags, (byte)(128 + body.Length % 128), (byte)(body.Length / 128), .. body]);
        else
            Feed([flags, (byte)body.Length, .. body]);
    }

    internal async Task<byte[]> ExpectAsync(byte header)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] frame = await _outgoing.Reader.ReadAsync(timeout.Token);
        Assert.Equal(header, frame[0]);
        int size = frame[1] & 127, offset = 2;
        if (frame[1] >= 128) size += frame[offset++] * 128;
        Assert.Equal(size, frame.Length - offset);
        return frame[offset..];
    }

    internal async Task<byte[]> SubscribeAsync(int qos, byte id = 1, bool resume = false,
        byte? result = null)
    {
        var connect = await ExpectAsync(0x10);
        Assert.Equal(new byte[] { 0, 4, 77, 81, 84, 84, 4 }, connect[..7]);
        Assert.Equal(60, BinaryPrimitives.ReadUInt16BigEndian(connect.AsSpan(8)));
        Feed(0x20, 2, resume ? (byte)1 : (byte)0, 0);
        var subscription = await ExpectAsync(0x82);
        Assert.Equal(new byte[] { 0, id, 0, 14 }, subscription[..4]);
        Assert.Equal("request/+/text", Encoding.UTF8.GetString(subscription[4..^1]));
        Assert.Equal(qos, subscription[^1]);
        Feed(0x90, 3, 0, id, result ?? (byte)qos);
        return connect;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (_remaining.IsEmpty)
        {
            if (!await _incoming.Reader.WaitToReadAsync(token)) return 0;
            _remaining = await _incoming.Reader.ReadAsync(token);
        }
        int count = Math.Min(3, Math.Min(_remaining.Length, buffer.Length));
        _remaining[..count].CopyTo(buffer);
        _remaining = _remaining[count..];
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
        _outgoing.Writer.WriteAsync(buffer.ToArray(), token);

    protected override void Dispose(bool disposing)
    {
        Closed = true;
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
