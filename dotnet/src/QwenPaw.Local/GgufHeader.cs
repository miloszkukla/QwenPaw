using System.Text;

namespace QwenPaw.Local;

/// <summary>Bounded structural checks for little-endian standalone GGUF v2/v3 models.</summary>
internal sealed class GgufHeader(BinaryReader reader, CancellationToken token)
{
    private const int MaxHeader = 256 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _scratch = new byte[65536];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private long _alignment = 32;

    internal static int Read(Stream source, CancellationToken token)
    {
        try
        {
            using var reader = new BinaryReader(source, Utf8, leaveOpen: true);
            return new GgufHeader(reader, token).ReadModel();
        }
        catch (Exception ex) when (ex is EndOfStreamException or OverflowException or DecoderFallbackException)
        {
            throw Invalid();
        }
    }

    private int ReadModel()
    {
        token.ThrowIfCancellationRequested();
        if (reader.ReadUInt32() != 0x46554747)
            throw Invalid();
        int version = reader.ReadInt32();
        if (version is not (2 or 3))
            throw new InvalidDataException("Choose a little-endian GGUF v2 or v3 model.");
        long tensors = reader.ReadInt64();
        long fields = reader.ReadInt64();
        if (tensors is < 1 or > 262144 || fields is < 1 or > 65536)
            throw Invalid();

        bool architecture = false;
        for (long i = 0; i < fields; i++)
        {
            token.ThrowIfCancellationRequested();
            string key = Name(512);
            if (!_names.Add(key)) throw Invalid();
            int type = reader.ReadInt32();
            switch (key)
            {
                case "general.architecture":
                    if (type != 8 || string.IsNullOrWhiteSpace(Name(128))) throw Invalid();
                    architecture = true;
                    break;
                case "general.type":
                    if (type != 8 || Name(128) != "model")
                        throw new InvalidDataException("Select a GGUF model instead of an adapter or projector.");
                    break;
                case "general.alignment":
                    if (type != 4) throw Invalid();
                    _alignment = reader.ReadUInt32();
                    if (_alignment is < 1 or > 1048576 || (_alignment & (_alignment - 1)) != 0)
                        throw Invalid();
                    break;
                case "split.count":
                case "split.no":
                case "split.tensors.count":
                    long expected = key == "split.count" ? 1 : key == "split.no" ? 0 : tensors;
                    if (Integer(type) != expected)
                        throw new InvalidDataException("Select a standalone GGUF. Split model shards cannot be registered.");
                    break;
                default:
                    SkipValue(type);
                    break;
            }
        }
        if (!architecture) throw new InvalidDataException("The GGUF is missing its model architecture.");
        _names.Clear();

        long end = 0;
        for (long i = 0; i < tensors; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!_names.Add(Name(63))) throw Invalid();
            int dimensions = reader.ReadInt32();
            if (dimensions is < 1 or > 4) throw Invalid();
            long width = reader.ReadInt64();
            if (width <= 0) throw Invalid();
            long elements = width;
            for (int d = 1; d < dimensions; d++)
            {
                long n = reader.ReadInt64();
                if (n <= 0) throw Invalid();
                elements = checked(elements * n);
            }
            var (block, bytes) = Block(reader.ReadInt32());
            long offset = reader.ReadInt64();
            if (width % block != 0 || offset != Align(end))
                throw Invalid();
            end = checked(offset + elements / block * bytes);
        }
        if (reader.BaseStream.Position > MaxHeader) throw Invalid();
        long payload = reader.BaseStream.Length - Align(reader.BaseStream.Position);
        if (payload < end || payload > Align(end)) throw Invalid();
        return version;
    }

    private void SkipValue(int type)
    {
        long count = 1;
        if (type == 9)
        {
            type = reader.ReadInt32();
            count = reader.ReadInt64();
            if (count is < 0 or > 16777216) throw Invalid();
        }
        if (type == 8)
        {
            if (count > 4194304) throw Invalid();
            for (long i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                Skip(reader.ReadInt64());
            }
            return;
        }
        int width = type switch
        {
            0 or 1 or 7 => 1,
            2 or 3 => 2,
            4 or 5 or 6 => 4,
            10 or 11 or 12 => 8,
            _ => throw Invalid()
        };
        Skip(count * width);
    }

    private long Integer(int type) => type switch
    {
        0 => reader.ReadByte(),
        1 => reader.ReadSByte(),
        2 => reader.ReadUInt16(),
        3 => reader.ReadInt16(),
        4 => reader.ReadUInt32(),
        5 => reader.ReadInt32(),
        10 or 11 => reader.ReadInt64(),
        _ => throw Invalid()
    };

    private string Name(int limit)
    {
        long length = reader.ReadInt64();
        if (length < 1 || length > limit || length > MaxHeader - reader.BaseStream.Position)
            throw Invalid();
        var bytes = _scratch.AsSpan(0, (int)length);
        reader.BaseStream.ReadExactly(bytes);
        string text = Utf8.GetString(bytes);
        if (text.Any(char.IsControl)) throw Invalid();
        return text;
    }

    private void Skip(long bytes)
    {
        if (bytes < 0 || bytes > MaxHeader - reader.BaseStream.Position)
            throw Invalid();
        while (bytes > 0)
        {
            token.ThrowIfCancellationRequested();
            int length = (int)Math.Min(bytes, _scratch.Length);
            reader.BaseStream.ReadExactly(_scratch.AsSpan(0, length));
            bytes -= length;
        }
    }

    private long Align(long value) => checked(value + _alignment - 1) & -_alignment;

    // GGML on-disk type ID -> (elements per quantization block, bytes per block).
    // Reject obsolete, repacked and unknown layouts instead of guessing an offset.
    private static (int Elements, int Bytes) Block(int type) => type switch
    {
        0 or 26 => (1, 4), 1 or 25 or 30 => (1, 2), 24 or 43 => (1, 1), 27 or 28 => (1, 8),
        2 or 20 => (32, 18), 3 => (32, 20), 6 => (32, 22), 7 => (32, 24), 8 => (32, 34), 9 => (32, 36),
        10 => (256, 84), 11 => (256, 110), 12 => (256, 144), 13 => (256, 176), 14 => (256, 210), 15 => (256, 292),
        16 or 35 => (256, 66), 17 => (256, 74), 18 => (256, 98), 19 => (256, 50),
        21 => (256, 110), 22 => (256, 82), 23 => (256, 136), 29 => (256, 56), 34 => (256, 54),
        39 => (32, 17), 40 => (64, 36), 41 => (128, 18), 42 => (64, 18),
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() =>
        new("The GGUF structure, tensor layout or payload size is invalid or unsupported.");
}