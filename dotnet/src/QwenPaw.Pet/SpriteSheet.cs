using System.Buffers.Binary;
using SkiaSharp;

namespace QwenPaw.Pet;

internal static class SpriteSheet
{
    internal static void Validate(byte[] bytes, string path)
    {
        var webp = Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase);
        if (webp)
            WebP(bytes);
        else
            Png(bytes);

        // A plausible extent is insufficient. Require the complete, static, orientation-neutral
        // image to decode at the one allowed atlas size before exposing the original bytes.
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != (webp ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Png)
            || codec.FrameCount > 1 || codec.EncodedOrigin != SKEncodedOrigin.TopLeft)
            throw Invalid();
        Dimensions((uint)codec.Info.Width, (uint)codec.Info.Height);
        var info = new SKImageInfo(PetAnimation.AtlasWidth, PetAnimation.AtlasHeight,
            SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() == IntPtr.Zero || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw Invalid();
    }

    private static void WebP(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 26 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WEBP"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != bytes.Length - 8)
            throw Invalid();
        var remaining = bytes[12..];
        bool extended = false, alpha = false, found = false;
        while (!remaining.IsEmpty)
        {
            if (found || remaining.Length < 8)
                throw Invalid();
            var tag = remaining[..4];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(remaining[4..]);
            if (size == 0 || size > remaining.Length - 8 || size + (size & 1) > remaining.Length - 8)
                throw Invalid();
            var payload = remaining.Slice(8, (int)size);
            remaining = remaining[(8 + (int)(size + (size & 1)))..];
            if (tag.SequenceEqual("VP8X"u8))
            {
                if (extended || size != 10 || payload[0] is not (0 or 0x10) ||
                    payload[1..4].IndexOfAnyExcept((byte)0) >= 0)
                    throw Invalid();
                Dimensions(OneBased24(payload[4..]), OneBased24(payload[7..]));
                extended = true;
            }
            else if (tag.SequenceEqual("ALPH"u8))
            {
                if (alpha || !extended)
                    throw Invalid();
                alpha = true;
            }
            else if (tag.SequenceEqual("VP8L"u8))
            {
                if (alpha || size < 6 || payload[0] != 0x2F)
                    throw Invalid();
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
                if (bits >> 29 != 0)
                    throw Invalid();
                Dimensions((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
                found = true;
            }
            else if (tag.SequenceEqual("VP8 "u8))
            {
                if (size < 11 || (payload[0] & 1) != 0 || payload[3] != 0x9D || payload[4] != 1 || payload[5] != 0x2A)
                    throw Invalid();
                Dimensions(BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) & 0x3FFFu,
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]) & 0x3FFFu);
                found = true;
            }
            else
                throw Invalid();
        }
        if (!found)
            throw Invalid();
    }

    private static uint OneBased24(ReadOnlySpan<byte> value) =>
        1u + value[0] + ((uint)value[1] << 8) + ((uint)value[2] << 16);

    private static void Png(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes.StartsWith(signature))
            throw Invalid();
        var remaining = bytes[8..];
        int chunks = 0;
        bool pixels = false;
        while (remaining.Length >= 12 && ++chunks <= 2048)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(remaining);
            if (length > remaining.Length - 12)
                throw Invalid();
            var tag = remaining[4..8];
            var payload = remaining.Slice(8, (int)length);
            var expected = BinaryPrimitives.ReadUInt32BigEndian(remaining[(8 + (int)length)..]);
            if (expected != PackageCrc.Compute(remaining.Slice(4, 4 + (int)length)))
                throw Invalid();
            remaining = remaining[(12 + (int)length)..];
            if (chunks == 1)
            {
                if (!tag.SequenceEqual("IHDR"u8) || length != 13 || payload[8] != 8 || payload[12] != 0)
                    throw Invalid();
                Dimensions(BinaryPrimitives.ReadUInt32BigEndian(payload), BinaryPrimitives.ReadUInt32BigEndian(payload[4..]));
            }
            else if (tag.SequenceEqual("IDAT"u8))
                pixels = true;
            else if (tag.SequenceEqual("IEND"u8))
            {
                if (!pixels || length != 0 || !remaining.IsEmpty)
                    throw Invalid();
                return;
            }
            else if (pixels || length > 1024 || !(tag.SequenceEqual("PLTE"u8) || tag.SequenceEqual("tRNS"u8)
                || tag.SequenceEqual("sRGB"u8) || tag.SequenceEqual("gAMA"u8)
                || tag.SequenceEqual("cHRM"u8) || tag.SequenceEqual("pHYs"u8)))
                throw Invalid();
        }
        throw Invalid();
    }

    private static void Dimensions(uint width, uint height)
    {
        if (width != PetAnimation.AtlasWidth || height != PetAnimation.AtlasHeight)
            throw new InvalidDataException("A pet sheet must be 1536 by 1872 pixels.");
    }

    private static InvalidDataException Invalid() =>
        new("Invalid pet sprite sheet. Use a static WebP or 8-bit non-interlaced PNG with no embedded metadata.");
}

internal static class PackageCrc
{
    private static readonly uint[] Table = CreateTable();

    internal static uint Compute(ReadOnlySpan<byte> data)
    {
        var value = uint.MaxValue;
        foreach (var b in data)
            value = (value >> 8) ^ Table[(value ^ b) & 255];
        return ~value;
    }

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var c = (uint)index;
            for (var bit = 0; bit < 8; bit++)
                c = (c >> 1) ^ ((c & 1) == 1 ? 0xedb88320u : 0u);
            table[index] = c;
        }
        return table;
    }
}
