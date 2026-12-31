using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.Channels;

/// <summary>MQTT 3.1.1 wire encoding. Bound the remaining length before allocating a body.</summary>
internal readonly record struct MqttPacket(byte Header, byte[] Body)
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxBody = 1024 * 1024;

    internal static async Task<MqttPacket> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, token);
        int length = 0;
        for (int shift = 0; ; shift += 7)
        {
            int value = prefix[1];
            length |= (value & 127) << shift;
            if (length > MaxBody || shift > 0 && value == 0 || shift == 14 && value >= 128)
                throw new InvalidDataException("Invalid or oversized MQTT packet.");
            if (value < 128) break;
            await stream.ReadExactlyAsync(prefix.AsMemory(1), token);
        }
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return new(prefix[0], body);
    }

    private static byte[] Frame(byte header, byte[] body)
    {
        if (body.Length > MaxBody)
            throw new ArgumentException("MQTT packet exceeds 1 MiB.");
        Span<byte> prefix = stackalloc byte[4];
        prefix[0] = header;
        int offset = 1;
        int remaining = body.Length;
        do
        {
            int value = remaining & 127;
            remaining >>= 7;
            prefix[offset++] = (byte)(remaining == 0 ? value : value | 128);
        } while (remaining > 0);
        return [.. prefix[..offset], .. body];
    }

    private static void Put(Stream stream, int number)
    {
        stream.WriteByte((byte)(number >> 8));
        stream.WriteByte((byte)number);
    }

    private static void Put(Stream stream, string value)
    {
        int length = Utf8.GetByteCount(value);
        if (length > ushort.MaxValue || value.Contains('\0'))
            throw new ArgumentException("Invalid MQTT string.");
        Put(stream, length);
        stream.Write(Utf8.GetBytes(value));
    }

    internal static byte[] Connect(string clientId, bool clean, string? user, string? password)
    {
        using var body = new MemoryStream();
        Put(body, "MQTT");
        body.WriteByte(4);
        body.WriteByte((byte)((clean ? 2 : 0) | (user == null ? 0 : 192)));
        Put(body, 60);
        Put(body, clientId);
        if (user != null)
        {
            Put(body, user);
            Put(body, password!);
        }
        return Frame(0x10, body.ToArray());
    }

    internal static byte[] Subscribe(ushort id, string filter, int qos)
    {
        using var body = new MemoryStream();
        Put(body, id);
        Put(body, filter);
        body.WriteByte((byte)qos);
        return Frame(0x82, body.ToArray());
    }

    internal static byte[] Publish(ushort id, string topic, string text, int qos)
    {
        if (Utf8.GetByteCount(text) > MaxBody)
            throw new ArgumentException("MQTT message exceeds 1 MiB.", nameof(text));
        using var body = new MemoryStream();
        Put(body, topic);
        if (qos > 0) Put(body, id);
        body.Write(Utf8.GetBytes(text));
        return Frame((byte)(0x30 | qos << 1), body.ToArray());
    }

    internal static byte[] Ack(byte header, ushort id) => [header, 2, (byte)(id >> 8), (byte)id];

    internal ushort PacketId(int expectedLength = 2)
    {
        if (Body.Length != expectedLength)
            throw new InvalidDataException("Invalid MQTT acknowledgement length.");
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(Body);
        return id != 0 ? id : throw new InvalidDataException("Invalid MQTT packet identifier.");
    }

    internal (string Topic, int Qos, ushort Id, int Offset) Publication()
    {
        int qos = (Header >> 1) & 3;
        if (qos > 2 || qos == 0 && (Header & 8) != 0 || Body.Length < 2)
            throw new InvalidDataException("Invalid MQTT PUBLISH.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(Body);
        int offset = length + 2;
        if (length == 0 || offset + (qos == 0 ? 0 : 2) > Body.Length)
            throw new InvalidDataException("Invalid MQTT topic length.");
        string topic = Utf8.GetString(Body, 2, length);
        if (qos == 0) return (topic, qos, 0, offset);
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(Body.AsSpan(offset));
        if (id == 0) throw new InvalidDataException("Missing MQTT PUBLISH identifier.");
        return (topic, qos, id, offset + 2);
    }
}
