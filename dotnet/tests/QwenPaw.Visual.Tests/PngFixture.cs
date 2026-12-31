using System.Buffers.Binary;
using System.IO.Compression;
using QwenPaw.Core;

namespace QwenPaw.Visual.Tests;

// A local pixel reader for the synthetic challenge. It never asks a model or opens a network connection.
internal sealed record PngFixture(int Width, int Height, byte[] Rgb)
{
    internal static PngFixture Decode(byte[] png)
    {
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        int cursor = 8;
        byte[] Chunk(string type)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(cursor, 4));
            Assert.Equal(type, System.Text.Encoding.ASCII.GetString(png, cursor + 4, 4));
            ReadOnlySpan<byte> crcInput = png.AsSpan(cursor + 4, length + 4);
            uint crc = uint.MaxValue;
            foreach (byte value in crcInput)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) == 1 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
            }
            Assert.Equal(~crc, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(cursor + 8 + length)));
            byte[] data = png.AsSpan(cursor + 8, length).ToArray();
            cursor += 12 + length;
            return data;
        }
        byte[] header = Chunk("IHDR");
        int width = BinaryPrimitives.ReadInt32BigEndian(header);
        int height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        Assert.Equal(new byte[] { 8, 2, 0, 0, 0 }, header[8..]);
        using var data = new MemoryStream(Chunk("IDAT"));
        using var decompressor = new ZLibStream(data, CompressionMode.Decompress);
        byte[] rgb = new byte[width * height * 3];
        for (int row = 0; row < height; row++)
        {
            Assert.Equal(0, decompressor.ReadByte());
            decompressor.ReadExactly(rgb.AsSpan(row * width * 3, width * 3));
        }
        Assert.Equal(-1, decompressor.ReadByte());
        Assert.Empty(Chunk("IEND"));
        Assert.Equal(png.Length, cursor);
        return new(width, height, rgb);
    }

    private string Signature(int left, int top, int scale)
    {
        byte[] glyph = new byte[8 * 16];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 8; x++)
                glyph[y * 8 + x] = Rgb[((top + y * scale) * Width + left + x * scale) * 3];
        return Convert.ToBase64String(glyph);
    }

    internal static string ReadChallenge(ChatMessage prompt)
    {
        var image = Assert.Single(prompt.Attachments!);
        Assert.Equal("image/png", image.MediaType);
        var challenge = Decode(Convert.FromBase64String(image.DataBase64));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var sheet = Decode(Assert.Single(VisualRenderer.Render(alphabet, cancellationToken: TestContext.Current.CancellationToken)).Png);
        var lookup = alphabet.Select((ch, index) => (ch, key: sheet.Signature(4 + index * 8, 4, 1)))
            .ToDictionary(x => x.key, x => x.ch);
        string code = string.Concat(Enumerable.Range(0, 6).Select(i => lookup[challenge.Signature(24 + i * 48, 24, 4)]));
        Assert.DoesNotContain(code, prompt.Text);
        Assert.DoesNotContain(code, image.Name);
        Assert.Null(prompt.Reasoning);
        return code;
    }
}
