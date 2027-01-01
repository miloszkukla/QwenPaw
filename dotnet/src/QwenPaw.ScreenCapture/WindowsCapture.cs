using System.Runtime.InteropServices;

namespace QwenPaw.ScreenCapture;

internal static class WindowsCapture
{
    internal static ScreenPixels Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const int virtualLeft = 76, virtualTop = 77, virtualWidth = 78, virtualHeight = 79;
        var left = GetSystemMetrics(virtualLeft);
        var top = GetSystemMetrics(virtualTop);
        var width = GetSystemMetrics(virtualWidth);
        var height = GetSystemMetrics(virtualHeight);
        var pixels = new ScreenPixels(width, height);
        nint desktop = 0, target = 0, bitmap = 0, previous = 0, bits = 0;
        try
        {
            desktop = GetDC(0);
            if (desktop == 0)
                throw Unavailable();
            target = CreateCompatibleDC(desktop);
            if (target == 0)
                throw Unavailable();
            var header = new BitmapInfo
            {
                Size = (uint)Marshal.SizeOf<BitmapInfo>(),
                Width = width,
                Height = -height, // Top-down DIB, including monitors above the primary.
                Planes = 1,
                BitCount = 32,
                ImageSize = (uint)pixels.Data.Length
            };
            bitmap = CreateDIBSection(desktop, ref header, 0, out bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                throw Unavailable();
            previous = SelectObject(target, bitmap);
            if (previous is 0 or -1)
                throw Unavailable();

            // Clear gaps in irregular multi-monitor layouts before the single copy.
            Marshal.Copy(pixels.Data, 0, bits, pixels.Data.Length);
            token.ThrowIfCancellationRequested();
            const uint sourceCopy = 0x00CC0020, includeLayeredWindows = 0x40000000;
            if (!BitBlt(target, 0, 0, width, height, desktop, left, top, sourceCopy | includeLayeredWindows)
                || !GdiFlush())
                throw Unavailable();
            token.ThrowIfCancellationRequested();
            Marshal.Copy(bits, pixels.Data, 0, pixels.Data.Length);
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
        finally
        {
            if (previous is not (0 or -1))
                SelectObject(target, previous);
            if (bitmap != 0)
            {
                if (bits != 0)
                    ClearMemory(bits, 0, (nuint)pixels.Data.Length);
                DeleteObject(bitmap);
            }
            if (target != 0)
                DeleteDC(target);
            if (desktop != 0)
                ReleaseDC(0, desktop);
        }
    }

    private static InvalidOperationException Unavailable() =>
        new("Windows could not capture the current interactive desktop.");

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint colors, out nint bits, nint section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);

    [DllImport("ucrtbase.dll", EntryPoint = "memset", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ClearMemory(nint address, int value, nuint count);
}
