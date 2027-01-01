using System.Security.Cryptography;

namespace QwenPaw.ScreenCapture;

/// <summary>A bounded, metadata-free RGB PNG. Dispose when preview is dismissed or copied.</summary>
public sealed class CapturedScreen : IDisposable
{
    private readonly object gate = new();
    private byte[]? png;

    public int Width { get; }
    public int Height { get; }
    public int OriginalWidth { get; }
    public int OriginalHeight { get; }
    public int ByteCount { get; }

    internal CapturedScreen(byte[] png, int width, int height, ScreenPixels source)
    {
        this.png = png;
        Width = width;
        Height = height;
        OriginalWidth = source.Width;
        OriginalHeight = source.Height;
        ByteCount = png.Length;
    }

    /// <summary>The stream borrows the preview buffer. Keep this object alive while decoding.</summary>
    public Stream OpenPng()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(png is null, this);
            return new MemoryStream(png, writable: false);
        }
    }

    /// <summary>Creates a caller-owned copy after an explicit attachment decision.</summary>
    public byte[] CopyPng()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(png is null, this);
            return png.ToArray();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (png is null)
                return;
            CryptographicOperations.ZeroMemory(png);
            png = null;
        }
    }
}

// Top-down BGRA with an ignored fourth byte. Never embed raw native buffers or metadata.
internal sealed class ScreenPixels : IDisposable
{
    internal const int MaximumDimension = 16_384;
    internal const int MaximumPixels = 33_554_432;
    internal int Width { get; }
    internal int Height { get; }
    internal byte[] Data { get; }

    internal ScreenPixels(int width, int height)
    {
        ValidateDimensions(width, height);
        Width = width;
        Height = height;
        Data = new byte[width * height * 4];
    }

    internal static void ValidateDimensions(long width, long height)
    {
        if (width is <= 0 or > MaximumDimension || height is <= 0 or > MaximumDimension || width * height > MaximumPixels)
            throw new InvalidOperationException("The desktop dimensions exceed the capture limits.");
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(Data);
}
