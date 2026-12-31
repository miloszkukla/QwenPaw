using System.Buffers.Binary;

namespace QwenPaw.Documents;

/// <summary>Expand repeated advance widths for PdfPig's TrueType subsetter, including composite glyph components.</summary>
internal static class FontMetrics
{
    internal static byte[] Expand(byte[] source)
    {
        var data = source;
        ushort Read16(int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
        int Read32(int offset) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
        void Write32(int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(offset), value);
        int Entry(ReadOnlySpan<byte> tag)
        {
            for (int i = 0; i < Read16(4); i++)
            {
                int offset = 12 + i * 16;
                if (data.AsSpan(offset, 4).SequenceEqual(tag)) return offset;
            }
            throw new InvalidDataException("A system font table is unavailable.");
        }
        int Checksum(int offset, int length)
        {
            int sum = 0;
            for (int i = 0; i < length; i += 4) sum = unchecked(sum + Read32(offset + i));
            return sum;
        }

        int head = Read32(Entry("head"u8) + 8);
        int hhea = Entry("hhea"u8);
        int header = Read32(hhea + 8);
        int metrics = Entry("hmtx"u8);
        int original = Read32(metrics + 8);
        ushort glyphs = Read16(Read32(Entry("maxp"u8) + 8) + 4);
        int count = Read16(header + 34);
        if (count < 1 || count >= glyphs) return source;
        int offset = (data.Length + 3) & ~3;
        data = new byte[offset + 4 * glyphs];
        source.CopyTo(data, 0);
        Array.Copy(source, original, data, offset, count * 4);
        for (int i = count; i < glyphs; i++)
        {
            // The hmtx tail stores bearings only. Each remaining glyph uses the last advance width.
            Array.Copy(source, original + (count - 1) * 4, data, offset + i * 4, 2);
            Array.Copy(source, original + count * 4 + (i - count) * 2, data, offset + i * 4 + 2, 2);
        }
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(header + 34), glyphs);
        Write32(hhea + 4, Checksum(header, Read32(hhea + 12)));
        Write32(metrics + 4, Checksum(offset, glyphs * 4));
        Write32(metrics + 8, offset);
        Write32(metrics + 12, glyphs * 4);
        Write32(head + 8, 0);
        Write32(head + 8, unchecked((int)0xb1b0afba - Checksum(0, data.Length)));
        return data;
    }
}
