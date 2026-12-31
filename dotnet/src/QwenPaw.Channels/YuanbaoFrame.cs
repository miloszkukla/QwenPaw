using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Channels;

// The wire numbers follow the bundled Yuanbao proto/conn.json and proto/biz.json descriptors.
// ConnMsg.data carries JSON for incoming pushes and protobuf for requests and responses.
internal sealed record YuanbaoFrame(int Type, string Command, string Module, string Id, byte[] Data,
    bool NeedsAck = false, int Status = 0)
{
    internal const string Access = "conn_access";
    internal const string Business = "yuanbao_openclaw_proxy";
    internal const string Direct = "send_c2c_message";
    internal const string Group = "send_group_message";
    internal const int Limit = 1024 * 1024;

    private static byte[] Pack(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        write(writer);
        return buffer.ToArray();
    }

    private static void Bytes(BinaryWriter writer, byte tag, byte[] value)
    {
        writer.Write(tag);
        writer.Write7BitEncodedInt(value.Length);
        writer.Write(value);
    }

    internal static YuanbaoFrame Bind(string bot, string source, string token) =>
        new(0, "auth-bind", Access, Guid.NewGuid().ToString("N"), Pack(body =>
        {
            body.Write((byte)10); body.Write("ybBot");
            Bytes(body, 18, Pack(auth =>
            {
                auth.Write((byte)10); auth.Write(bot);
                auth.Write((byte)18); auth.Write(source);
                auth.Write((byte)26); auth.Write(token);
            }));
            Bytes(body, 26, Pack(device =>
            {
                device.Write((byte)82); device.Write("16");
            }));
        }));

    internal static YuanbaoFrame Message(bool group, string destination, string bot, string text)
    {
        uint random = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
        var data = Pack(body =>
        {
            body.Write((byte)18); body.Write(destination);
            body.Write((byte)26); body.Write(bot);
            if (group)
            {
                body.Write((byte)42);
                body.Write(random.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                body.Write((byte)32);
                body.Write7BitEncodedInt64(random);
            }
            Bytes(body, group ? (byte)50 : (byte)42, Pack(element =>
            {
                element.Write((byte)10); element.Write("TIMTextElem");
                Bytes(element, 18, Pack(content =>
                {
                    content.Write((byte)10); content.Write(text);
                }));
            }));
        });
        return new(0, group ? Group : Direct, Business, Guid.NewGuid().ToString("N"), data);
    }

    internal byte[] Encode(int sequence) => Pack(frame =>
    {
        Bytes(frame, 10, Pack(head =>
        {
            if (Type != 0)
            {
                head.Write((byte)8); head.Write7BitEncodedInt(Type);
            }
            head.Write((byte)18); head.Write(Command);
            head.Write((byte)24); head.Write7BitEncodedInt(sequence);
            head.Write((byte)34); head.Write(Id);
            head.Write((byte)42); head.Write(Module);
            if (NeedsAck)
            {
                head.Write((byte)48); head.Write(true);
            }
            if (Status != 0)
            {
                head.Write((byte)80); head.Write7BitEncodedInt64(Status);
            }
        }));
        if (Data.Length != 0) Bytes(frame, 18, Data);
    });

    internal static YuanbaoFrame Decode(byte[] data)
    {
        var frame = new Fields(data);
        var head = new Fields(frame.Bytes(1));
        string command = head.Text(2);
        if (command.Length == 0) throw Malformed();
        return new(head.Int(1), command, head.Text(5), head.Text(4), frame.Bytes(2),
            head.Int(6) != 0, head.Int(10));
    }

    // Field 1 holds the business or authentication code, or the heartbeat interval on a ping.
    internal int Code => new Fields(Data).Int(1);

    private static InvalidDataException Malformed() => new("Malformed Yuanbao protobuf message.");

    internal sealed class Fields
    {
        private readonly Dictionary<int, object> _values = [];
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal Fields(byte[] data)
        {
            if (data.Length > Limit) throw Malformed();
            using var stream = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(stream);
            try
            {
                while (stream.Position < stream.Length)
                {
                    int tag = reader.Read7BitEncodedInt();
                    int number = tag >> 3;
                    if (number < 1 || _values.Count >= 64) throw Malformed();
                    object value = (tag & 7) switch
                    {
                        0 => reader.Read7BitEncodedInt64(),
                        1 => reader.ReadUInt64(),
                        2 => ReadBytes(reader),
                        5 => reader.ReadUInt32(),
                        _ => throw Malformed()
                    };
                    if (!_values.TryAdd(number, value)) throw Malformed();
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or FormatException)
            {
                throw Malformed();
            }
        }

        private static byte[] ReadBytes(BinaryReader reader)
        {
            int length = reader.Read7BitEncodedInt();
            if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw Malformed();
            return reader.ReadBytes(length);
        }

        internal int Int(int number) => !_values.TryGetValue(number, out var value) ? 0 :
            value is long n && n is >= int.MinValue and <= int.MaxValue ? (int)n : throw Malformed();

        internal byte[] Bytes(int number) => !_values.TryGetValue(number, out var value) ? [] :
            value as byte[] ?? throw Malformed();

        internal string Text(int number)
        {
            try { return Utf8.GetString(Bytes(number)); }
            catch (DecoderFallbackException) { throw Malformed(); }
        }
    }
}
