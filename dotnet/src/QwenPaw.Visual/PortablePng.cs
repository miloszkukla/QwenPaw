using System.Buffers.Binary;
using System.IO.Compression;

namespace QwenPaw.Visual;

/// <summary>Minimal 8-bit RGB PNG encoder. Only image data and required framing are emitted.</summary>
internal static class PortablePng
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) == 1 ? 0xedb88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static void Chunk(Stream buffer, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, payload.Length);
        buffer.Write(field);
        buffer.Write(kind);
        buffer.Write(payload);
        uint crc = uint.MaxValue;
        foreach (byte value in kind) crc = Table[(crc ^ value) & 255] ^ (crc >> 8);
        foreach (byte value in payload) crc = Table[(crc ^ value) & 255] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(field, ~crc);
        buffer.Write(field);
    }

    internal static byte[] Encode(byte[] rgb, int width, int height, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        buffer.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 2;
        Chunk(buffer, "IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var stream = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int row = 0; row < height; row++)
            {
                token.ThrowIfCancellationRequested();
                stream.WriteByte(0);
                stream.Write(rgb, row * width * 3, width * 3);
            }
        }
        Chunk(buffer, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(buffer, "IEND"u8, []);
        return buffer.ToArray();
    }
}
