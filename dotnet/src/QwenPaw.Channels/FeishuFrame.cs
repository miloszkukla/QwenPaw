using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels;

// Feishu pbbp2.Frame. Keep the original protobuf envelope, including unknown fields,
// so the response has the same sequence, log ID, service, method and headers.
internal sealed class FeishuFrame
{
    internal const int Limit = 1024 * 1024;
    internal int Method { get; private set; }
    internal Dictionary<string, string> Headers { get; } = new(StringComparer.Ordinal);
    internal byte[] Payload { get; set; } = [];
    private readonly MemoryStream _envelope = new();

    internal static FeishuFrame Decode(byte[] bytes)
    {
        if (bytes.Length > Limit)
            throw new InvalidDataException("Oversized Feishu frame.");
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(buffer);
        var frame = new FeishuFrame();
        int required = 0;
        while (buffer.Position < buffer.Length)
        {
            int start = (int)buffer.Position;
            int tag = reader.Read7BitEncodedInt();
            int number = tag >> 3;
            if (number <= 0)
                throw new InvalidDataException("Invalid Feishu protobuf field.");
            if (number <= 4 && (tag & 7) == 0)
            {
                var value = reader.Read7BitEncodedInt64();
                if (number == 4)
                    frame.Method = checked((int)value);
                required |= 1 << (number - 1);
            }
            else if (tag == 42)
            {
                if (frame.Headers.Count >= 64)
                    throw new InvalidDataException("Too many Feishu headers.");
                using var header = new BinaryReader(new MemoryStream(ReadField(reader)));
                string? key = null, value = null;
                while (header.BaseStream.Position < header.BaseStream.Length)
                {
                    int field = header.Read7BitEncodedInt();
                    if (field == 10)
                        key = Encoding.UTF8.GetString(ReadField(header));
                    else if (field == 18)
                        value = Encoding.UTF8.GetString(ReadField(header));
                    else
                        Skip(header, field);
                }
                if (key == null || value == null || !frame.Headers.TryAdd(key, value))
                    throw new InvalidDataException("Missing or repeated Feishu header.");
            }
            else if (tag == 66)
            {
                frame.Payload = ReadField(reader);
                continue;
            }
            else
            {
                Skip(reader, tag);
            }
            frame._envelope.Write(bytes, start, (int)buffer.Position - start);
        }
        if (required != 15 || frame.Method is not (0 or 1))
            throw new InvalidDataException("Incomplete Feishu envelope.");
        return frame;
    }

    private static byte[] ReadField(BinaryReader reader)
    {
        int length = reader.Read7BitEncodedInt();
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid Feishu field length.");
        return reader.ReadBytes(length);
    }

    private static void Skip(BinaryReader reader, int tag)
    {
        switch (tag & 7)
        {
            case 0: reader.Read7BitEncodedInt64(); break;
            case 1: reader.ReadUInt64(); break;
            case 2: ReadField(reader); break;
            case 5: reader.ReadUInt32(); break;
            default: throw new InvalidDataException("Invalid Feishu protobuf wire type.");
        }
    }

    private static void Header(BinaryWriter target, string name, string value)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write((byte)10);
        writer.Write(name);
        writer.Write((byte)18);
        writer.Write(value);
        target.Write((byte)42);
        target.Write7BitEncodedInt((int)data.Length);
        target.Write(data.GetBuffer(), 0, (int)data.Length);
    }

    internal static byte[] Ping(int service)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(new byte[] { 8, 0, 16, 0, 24 });
        writer.Write7BitEncodedInt(service);
        writer.Write(new byte[] { 32, 0 });
        Header(writer, "type", "ping");
        return data.ToArray();
    }

    internal byte[] Acknowledge(int code, long milliseconds)
    {
        using var data = new MemoryStream();
        _envelope.WriteTo(data);
        using var writer = new BinaryWriter(data);
        Header(writer, "biz_rt", milliseconds.ToString(CultureInfo.InvariantCulture));
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { code });
        writer.Write((byte)66);
        writer.Write7BitEncodedInt(payload.Length);
        writer.Write(payload);
        return data.ToArray();
    }
}

internal sealed class FeishuFragments
{
    private sealed class Assembly(int total)
    {
        internal readonly long Started = Environment.TickCount64;
        internal readonly byte[]?[] Parts = new byte[total][];
        internal int Size;
    }

    private readonly Dictionary<string, Assembly> _pending = new(StringComparer.Ordinal);

    internal bool Complete(FeishuFrame frame)
    {
        if (!int.TryParse(frame.Headers.GetValueOrDefault("sum", "1"), out int total) || total is < 1 or > 128)
            throw new InvalidDataException("Invalid Feishu fragment count.");
        if (total == 1)
            return true;
        if (!int.TryParse(frame.Headers.GetValueOrDefault("seq"), out int sequence) ||
            sequence < 0 || sequence >= total ||
            !frame.Headers.TryGetValue("message_id", out var id) || string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("Invalid Feishu fragment identity.");

        foreach (var pair in _pending)
            if (Environment.TickCount64 - pair.Value.Started > 5000)
                _pending.Remove(pair.Key);
        if (!_pending.TryGetValue(id, out var item))
        {
            if (_pending.Count >= 16)
                throw new InvalidDataException("Too many pending Feishu events.");
            _pending.Add(id, item = new Assembly(total));
        }

        if (item.Parts.Length != total)
            throw new InvalidDataException("Inconsistent Feishu fragment count.");
        if (item.Parts[sequence] is { } prior)
        {
            if (!prior.AsSpan().SequenceEqual(frame.Payload))
                throw new InvalidDataException("Conflicting Feishu fragment.");
            return false;
        }
        item.Size += frame.Payload.Length;
        if (item.Size > FeishuFrame.Limit)
            throw new InvalidDataException("Oversized Feishu event.");
        item.Parts[sequence] = frame.Payload;
        if (item.Parts.Any(part => part == null))
            return false;
        _pending.Remove(id);
        frame.Payload = item.Parts.SelectMany(part => part!).ToArray();
        return true;
    }
}
