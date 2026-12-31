using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace QwenPaw.MediaTools;

internal static partial class MediaFormat
{
    private static MediaDetails Png(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
        data = data[8..];
        int width = 0, height = 0, depth = 0, color = 0, parts = 0;
        bool interlaced = false, palette = false, afterPixels = false;
        using var compressed = new MemoryStream();
        while (data.Length >= 12)
        {
            token.ThrowIfCancellationRequested();
            Require(++parts <= MaxParts);
            int size = Big32(data);
            Require(size <= data.Length - 12);
            string type = Encoding.ASCII.GetString(data.Slice(4, 4));
            Require(type.All(char.IsAsciiLetter) && (parts != 1 || type == "IHDR"));
            uint crc = uint.MaxValue;
            foreach (byte value in data.Slice(4, size + 4))
                crc = PngCrc[(crc ^ value) & 255] ^ crc >> 8;
            Require(~crc == BinaryPrimitives.ReadUInt32BigEndian(data[(8 + size)..]));
            var block = data.Slice(8, size);
            data = data[(12 + size)..];

            if (compressed.Length != 0 && type != "IDAT") afterPixels = true;
            switch (type)
            {
                case "IHDR":
                    Require(parts == 1 && size == 13);
                    width = Big32(block);
                    height = Big32(block[4..]);
                    Dimensions(width, height);
                    depth = block[8];
                    color = block[9];
                    Require(color switch
                    {
                        0 => depth is 1 or 2 or 4 or 8 or 16,
                        3 => depth is 1 or 2 or 4 or 8,
                        2 or 4 or 6 => depth is 8 or 16,
                        _ => false
                    });
                    Require(block[10] == 0 && block[11] == 0 && block[12] <= 1);
                    interlaced = block[12] != 0;
                    break;
                case "PLTE":
                    Require(!palette && compressed.Length == 0 && size is >= 3 and <= 768 && size % 3 == 0);
                    palette = true;
                    break;
                case "IDAT":
                    Require(!afterPixels && (color != 3 || palette));
                    compressed.Write(block);
                    break;
                case "IEND":
                    Require(size == 0 && data.IsEmpty && compressed.Length >= 6);
                    int channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, _ => 4 };
                    ValidatePixels(compressed, width, height, depth * channels, interlaced, token);
                    return new(MediaKind.Image, "image/png", width, height);
                default:
                    Require(char.IsAsciiLetterLower(type[0]) && size <= 256 * 1024 &&
                        type is not ("acTL" or "fcTL" or "fdAT" or "zTXt" or "iCCP") &&
                        (type != "iTXt" || !block.Contains((byte)1)));
                    break;
            }
        }
        throw new InvalidDataException();
    }

    private static void ValidatePixels(MemoryStream input, int width, int height, int bits, bool interlaced,
        CancellationToken token)
    {
        input.Position = 0;
        using var unpack = new ZLibStream(input, CompressionMode.Decompress);
        var row = new byte[(width * bits + 7) / 8 + 1];
        ReadOnlySpan<(int X, int Y, int Dx, int Dy)> passes = interlaced
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
               (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        int remaining = 64 * 1024 * 1024;
        foreach (var (x, y, dx, dy) in passes)
        {
            if (x >= width || y >= height) continue;
            int samples = (width - x + dx - 1) / dx;
            int count = 1 + (samples * bits + 7) / 8;
            for (int line = y; line < height; line += dy)
            {
                token.ThrowIfCancellationRequested();
                Require((remaining -= count) >= 0);
                unpack.ReadExactly(row.AsSpan(0, count));
                Require(row[0] <= 4);
            }
        }
        Require(unpack.ReadByte() == -1);
    }

    private static MediaDetails Jpeg(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.Length > 10 && data[0] == 255 && data[1] == 216);
        int width = 0, height = 0, offset = 2, parts = 0, scans = 0;
        bool table = false;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            Require(++parts <= MaxParts && data[offset] == 255);
            while (offset < data.Length && data[offset] == 255) offset++;
            Require(offset < data.Length);
            byte marker = data[offset++];
            if (marker == 217)
            {
                Require(offset == data.Length && width > 0 && table && scans > 0);
                return new(MediaKind.Image, "image/jpeg", width, height);
            }
            Require(marker is not (0 or 1 or >= 208 and <= 216) && data.Length - offset >= 2);
            int size = Big16(data[offset..]);
            Require(size >= 2 && size <= data.Length - offset);
            var block = data.Slice(offset + 2, size - 2);
            offset += size;
            if (marker is 192 or 193 or 194)
            {
                Require(width == 0 && block.Length >= 9 && block[0] == 8 &&
                    block[5] is 1 or 3 or 4 && block.Length == 6 + block[5] * 3);
                height = Big16(block[1..]);
                width = Big16(block[3..]);
                Dimensions(width, height);
            }
            else if (marker == 219)
            {
                Require(block.Length >= 65);
                table = true;
            }
            else if (marker == 218)
            {
                Require(width > 0 && block.Length >= 6 && block[0] is >= 1 and <= 4 &&
                    block.Length == 4 + 2 * block[0] && ++scans <= 128);
                int start = offset;
                while (offset + 1 < data.Length)
                {
                    if (data[offset] != 255) offset++;
                    else if (data[offset + 1] is 0 or >= 208 and <= 215) offset += 2;
                    else break;
                }
                Require(offset > start);
            }
            else Require(marker is 196 or 221 or 254 or >= 224 and <= 239);
        }
        throw new InvalidDataException();
    }

    private static MediaDetails Gif(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.Length >= 14 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)));
        int width = Little16(data[6..]), height = Little16(data[8..]);
        Dimensions(width, height);
        int offset = 13 + Palette(data[10]), parts = 0, frames = 0;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            Require(++parts <= MaxParts);
            byte tag = data[offset++];
            if (tag == 59)
            {
                Require(frames != 0 && offset == data.Length);
                return new(MediaKind.Image, "image/gif", width, height);
            }
            if (tag == 33) offset++;
            else
            {
                Require(tag == 44 && data.Length - offset >= 9);
                var frame = data[offset..];
                int w = Little16(frame[4..]), h = Little16(frame[6..]);
                Require(w > 0 && h > 0 && Little16(frame) + w <= width && Little16(frame[2..]) + h <= height &&
                    ++frames <= 256 && (long)frames * width * height <= 64_000_000);
                offset += 9 + Palette(frame[8]);
                Require(data.Length - offset >= 3 && data[offset++] is >= 2 and <= 8 && data[offset] > 0);
            }
            while (true)
            {
                Require(offset < data.Length);
                int size = data[offset++];
                if (size == 0) break;
                offset += size;
            }
        }
        throw new InvalidDataException();

        static int Palette(byte flags) => (flags & 128) != 0 ? 3 * (2 << (flags & 7)) : 0;
    }

    private static MediaDetails WebP(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Require(data.Length >= 26 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) &&
            Little32(data[4..]) == data.Length - 8);
        data = data[12..];
        int width = 0, height = 0, parts = 0;
        bool picture = false;
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            Require(++parts <= MaxParts);
            var block = RiffChunk(ref data, out string type);
            int w, h;
            switch (type)
            {
                case "VP8X":
                    Require(parts == 1 && block.Length == 10 && (block[0] & 2) == 0);
                    width = Little24(block[4..]) + 1;
                    height = Little24(block[7..]) + 1;
                    Dimensions(width, height);
                    continue;
                case "VP8 ":
                    Require(block.Length > 10 && (block[0] & 1) == 0 && block[3] == 157 &&
                        block[4] == 1 && block[5] == 42);
                    w = Little16(block[6..]) & 16383;
                    h = Little16(block[8..]) & 16383;
                    break;
                case "VP8L":
                    Require(block.Length > 5 && block[0] == 47 && (block[4] & 224) == 0);
                    w = 1 + (Little16(block[1..]) & 16383);
                    h = 1 + ((Little24(block[2..]) >> 6) & 16383);
                    break;
                default:
                    Require(type is "ALPH" or "ICCP" or "EXIF" or "XMP ");
                    continue;
            }
            Dimensions(w, h);
            Require(!picture && (width == 0 || width == w && height == h));
            (width, height, picture) = (w, h, true);
        }
        Require(picture);
        return new(MediaKind.Image, "image/webp", width, height);
    }

    private static MediaDetails Bitmap(ReadOnlySpan<byte> data)
    {
        Require(data.Length >= 54 && data.StartsWith("BM"u8) && Little32(data[2..]) == data.Length &&
            Little32(data[14..]) == 40 && Little16(data[26..]) == 1 && Little32(data[30..]) == 0);
        int width = Little32(data[18..]), height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data[22..]));
        int bits = Little16(data[28..]), offset = Little32(data[10..]);
        Dimensions(width, height);
        Require(bits is 24 or 32 && offset == 54 && (long)((width * bits + 31) / 32 * 4) * height == data.Length - offset);
        return new(MediaKind.Image, "image/bmp", width, height);
    }
}
