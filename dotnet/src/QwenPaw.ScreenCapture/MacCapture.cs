using System.Runtime.InteropServices;

namespace QwenPaw.ScreenCapture;

internal static class MacCapture
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    internal static ScreenPixels Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Preflight only. Permission changes and any system prompts belong to the owner.
        if (!CGPreflightScreenCaptureAccess())
            throw new UnauthorizedAccessException("Screen Recording access is required in macOS Privacy & Security.");
        var display = CGMainDisplayID();
        if (display == 0)
            throw Unavailable();
        ScreenPixels.ValidateDimensions((long)CGDisplayPixelsWide(display), (long)CGDisplayPixelsHigh(display));
        token.ThrowIfCancellationRequested();
        var image = CGDisplayCreateImage(display);
        if (image == 0)
            throw Unavailable();
        ScreenPixels? pixels = null;
        GCHandle pinned = default;
        nint space = 0, context = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var width = CGImageGetWidth(image);
            var height = CGImageGetHeight(image);
            ScreenPixels.ValidateDimensions((long)width, (long)height);
            pixels = new ScreenPixels((int)width, (int)height);
            pinned = GCHandle.Alloc(pixels.Data, GCHandleType.Pinned);
            space = CGColorSpaceCreateDeviceRGB();
            if (space == 0)
                throw Unavailable();
            const uint byteOrder32Little = 0x2000, noneSkipFirst = 6;
            context = CGBitmapContextCreate(pinned.AddrOfPinnedObject(), width, height, 8, width * 4,
                space, byteOrder32Little | noneSkipFirst);
            if (context == 0)
                throw Unavailable();
            token.ThrowIfCancellationRequested();
            CGContextDrawImage(context, new Rectangle(0, 0, (double)width, (double)height), image);
            CGContextFlush(context);
            return pixels;
        }
        catch
        {
            pixels?.Dispose();
            throw;
        }
        finally
        {
            if (context != 0)
                CGContextRelease(context);
            if (space != 0)
                CGColorSpaceRelease(space);
            if (pinned.IsAllocated)
                pinned.Free();
            CGImageRelease(image);
        }
    }

    private static InvalidOperationException Unavailable() =>
        new("macOS could not capture the main display. Check Screen Recording access or attach an image manually.");

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rectangle(double X, double Y, double Width, double Height);

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightScreenCaptureAccess();

    [DllImport(CoreGraphics)] private static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayPixelsWide(uint display);
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayPixelsHigh(uint display);
    [DllImport(CoreGraphics)] private static extern nint CGDisplayCreateImage(uint display);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetWidth(nint image);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetHeight(nint image);
    [DllImport(CoreGraphics)] private static extern void CGImageRelease(nint image);
    [DllImport(CoreGraphics)] private static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(CoreGraphics)] private static extern void CGColorSpaceRelease(nint space);
    [DllImport(CoreGraphics)] private static extern void CGContextDrawImage(nint context, Rectangle area, nint image);
    [DllImport(CoreGraphics)] private static extern void CGContextFlush(nint context);
    [DllImport(CoreGraphics)] private static extern void CGContextRelease(nint context);

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreate(nint data, nuint width, nuint height, nuint bitsPerComponent,
        nuint bytesPerRow, nint colorSpace, uint bitmapInfo);
}
