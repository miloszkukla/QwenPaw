using System.Buffers.Binary;
using System.Text;
using SkiaSharp;

namespace QwenPaw.ScreenCapture.Tests;

public class PngTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void SyntheticTopDownBgraIsEncodedAsOpaqueRgbWithoutMetadata()
    {
        using var source = new ScreenPixels(2, 2);
        byte[] fixture =
        [
            0, 0, 255, 0, 0, 255, 0, 127,
            255, 0, 0, 255, 1, 2, 3, 0
        ];
        fixture.CopyTo(source.Data, 0);
        using var result = PngPreview.Create(source, Token);
        Assert.Equal(2, result.Width);
        Assert.Equal(2, result.Height);
        Assert.Equal(2, result.OriginalWidth);
        Assert.Equal(2, result.OriginalHeight);
        Assert.Equal(result.ByteCount, result.CopyPng().Length);
        var bytes = result.CopyPng();
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        var chunks = new List<string>();
        var next = 8;
        while (next < bytes.Length)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(next));
            chunks.Add(Encoding.ASCII.GetString(bytes, next + 4, 4));
            next += size + 12;
        }
        Assert.Equal(bytes.Length, next);
        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks);
        using var bitmap = SKBitmap.Decode(bytes);
        Assert.NotNull(bitmap);
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Lime, bitmap.GetPixel(1, 0));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(0, 1));
        Assert.Equal(new SKColor(3, 2, 1, 255), bitmap.GetPixel(1, 1));
    }

    [Fact]
    public void PreviewStreamsBorrowTheBufferAndCopiesRemainIndependentAfterDisposal()
    {
        using var pixels = new ScreenPixels(4, 4);
        var result = PngPreview.Create(pixels, Token);
        var confirmed = result.CopyPng();
        var copy = result.CopyPng();
        copy[0] = 0;
        using var first = result.OpenPng();
        using var second = result.OpenPng();
        Assert.False(first.CanWrite);
        Assert.False(Assert.IsType<MemoryStream>(first).TryGetBuffer(out _));
        Assert.Equal(137, first.ReadByte());
        Assert.Equal(0, second.Position);
        Assert.Throws<NotSupportedException>(() => first.WriteByte(0));
        result.Dispose();
        result.Dispose();
        var cleared = new byte[result.ByteCount];
        second.ReadExactly(cleared);
        Assert.All(cleared, b => Assert.Equal(0, b));
        Assert.Equal(137, confirmed[0]);
        Assert.Throws<ObjectDisposedException>(() => result.OpenPng());
        Assert.Throws<ObjectDisposedException>(() => result.CopyPng());
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(1920, 1200, 1920, 1200)]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(1200, 2400, 600, 1200)]
    [InlineData(16384, 1, 1920, 1)]
    [InlineData(1, 16384, 1, 1200)]
    public void RequestedExtentIsBoundedWithoutCroppingOrUpscaling(int width, int height, int expectedWidth, int expectedHeight)
    {
        using var source = new ScreenPixels(width, height);
        source.Data.AsSpan().Fill(63);
        using var result = PngPreview.Create(source, Token);
        Assert.Equal(expectedWidth, result.Width);
        Assert.Equal(expectedHeight, result.Height);
        Assert.Equal(width, result.OriginalWidth);
        Assert.Equal(height, result.OriginalHeight);
        Assert.InRange(result.ByteCount, 1, ScreenCaptureService.MaximumBytes);
        using var png = result.OpenPng();
        using var image = SKBitmap.Decode(png);
        Assert.NotNull(image);
        Assert.Equal(expectedWidth, image.Width);
        Assert.Equal(expectedHeight, image.Height);
        Assert.Equal(new SKColor(63, 63, 63, 255), image.GetPixel(expectedWidth - 1, expectedHeight - 1));
    }

    [Fact]
    public void IncompressiblePixelsAreResampledWithinTheByteBudget()
    {
        using var pixels = new ScreenPixels(1920, 1200);
        new Random(11).NextBytes(pixels.Data);
        using var result = PngPreview.Create(pixels, Token);
        Assert.InRange(result.ByteCount, 1, ScreenCaptureService.MaximumBytes);
        Assert.InRange(result.Width, 500, 1919);
        Assert.InRange(result.Height, 300, 1199);
        Assert.InRange((double)result.Width / result.Height, 1.59, 1.61);
        using var png = result.OpenPng();
        using var image = SKBitmap.Decode(png);
        Assert.NotNull(image);
        Assert.Equal(result.Width, image.Width);
        Assert.Equal(result.Height, image.Height);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(20, 0)]
    [InlineData(10, -1)]
    [InlineData(8192, 8192)]
    [InlineData(16385, 1)]
    [InlineData(1, 16385)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void UnsafeInputDimensionsFailBeforeAllocation(int width, int height)
    {
        Assert.Throws<InvalidOperationException>(() => new ScreenPixels(width, height));
    }

    [Fact]
    public void SourcePixelDisposalClearsTheManagedArray()
    {
        var pixels = new ScreenPixels(8, 8);
        pixels.Data.AsSpan().Fill(123);
        var owned = pixels.Data;
        pixels.Dispose();
        Assert.All(owned, b => Assert.Equal(0, b));
    }

    [Fact]
    public void CancellationPreventsEncoding()
    {
        using var source = new ScreenPixels(2, 2);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PngPreview.Create(source, cancelled.Token));
    }
}
