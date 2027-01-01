using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace QwenPaw.ScreenCapture;

internal static class PngPreview
{
    private static readonly uint[] CrcTable = BuildTable();
    private const int DataStart = 41;
    private const int TrailerLength = 16;

    internal static CapturedScreen Create(ScreenPixels pixels, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scale = Math.Min(1, Math.Min((double)ScreenCaptureService.MaximumWidth / pixels.Width,
            (double)ScreenCaptureService.MaximumHeight / pixels.Height));
        var width = Math.Max(1, (int)Math.Round(pixels.Width * scale));
        var height = Math.Max(1, (int)Math.Round(pixels.Height * scale));
        var scratch = new byte[ScreenCaptureService.MaximumBytes];
        var row = new byte[1 + width * 3];
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var bytes = Encode(pixels, width, height, row, scratch, token);
                    token.ThrowIfCancellationRequested();
                    return new(scratch.AsSpan(0, bytes).ToArray(), width, height, pixels);
                }
                catch (OutputFullException) when (width > 1 || height > 1)
                {
                    // The PNG was too large. Resample the same snapshot with a smaller bound.
                    width = Math.Max(1, width * 3 / 4);
                    height = Math.Max(1, height * 3 / 4);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(row);
            CryptographicOperations.ZeroMemory(scratch);
        }
    }

    private static int Encode(ScreenPixels source, int width, int height, byte[] row, byte[] buffer, CancellationToken token)
    {
        // Only IHDR, a single IDAT and IEND are emitted. No titles, file paths or text chunks.
        ReadOnlySpan<byte> prefix = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        prefix.CopyTo(buffer);
        Write(buffer, 16, (uint)width);
        Write(buffer, 20, (uint)height);
        buffer[24] = 8; // Eight bits per component.
        buffer[25] = 2; // RGB.
        Write(buffer, 29, Crc(buffer.AsSpan(12, 17)));
        "IDAT"u8.CopyTo(buffer.AsSpan(37));
        using var output = new Payload(buffer);
        using (var compressed = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                Sample(source, row, y, width, height);
                compressed.Write(row, 0, 1 + width * 3);
            }
        }
        var end = output.End;
        Write(buffer, 33, (uint)(end - DataStart));
        Write(buffer, end, Crc(buffer.AsSpan(37, end - 37)));
        ReadOnlySpan<byte> trailer = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];
        trailer.CopyTo(buffer.AsSpan(end + 4));
        return end + TrailerLength;
    }

    private static void Sample(ScreenPixels source, byte[] row, int y, int width, int height)
    {
        var top = y * source.Height / height;
        var bottom = (y + 1) * source.Height / height;
        int previousR = 0, previousG = 0, previousB = 0;
        row[0] = 1; // PNG Sub filter.
        var position = 1;
        for (var x = 0; x < width; x++)
        {
            var left = x * source.Width / width;
            var right = (x + 1) * source.Width / width;
            int red = 0, green = 0, blue = 0;
            for (var srcY = top; srcY < bottom; srcY++)
            {
                var i = (srcY * source.Width + left) * 4;
                for (var srcX = left; srcX < right; srcX++, i += 4)
                {
                    blue += source.Data[i];
                    green += source.Data[i + 1];
                    red += source.Data[i + 2];
                }
            }
            var count = (bottom - top) * (right - left);
            red = (red + count / 2) / count;
            green = (green + count / 2) / count;
            blue = (blue + count / 2) / count;
            row[position++] = unchecked((byte)(red - previousR));
            row[position++] = unchecked((byte)(green - previousG));
            row[position++] = unchecked((byte)(blue - previousB));
            previousR = red;
            previousG = green;
            previousB = blue;
        }
    }

    private static void Write(byte[] buffer, int index, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(index), value);

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
            crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 1 ? 0xedb88320u : 0u);
            table[index] = value;
        }
        return table;
    }

    private sealed class OutputFullException : IOException;

    private sealed class Payload(byte[] buffer) : Stream
    {
        internal int End { get; private set; } = DataStart;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => End - DataStart;
        public override long Position { get => Length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] data, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] data, int offset, int count) => Write(data.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            if (data.Length > buffer.Length - End - TrailerLength)
                throw new OutputFullException();
            data.CopyTo(buffer.AsSpan(End));
            End += data.Length;
        }
    }
}
