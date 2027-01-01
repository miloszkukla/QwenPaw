using System.Globalization;
using System.Runtime.InteropServices;

namespace QwenPaw.ScreenCapture;

internal static class X11Capture
{
    private const string Xcb = "libxcb.so.1";

    internal static ScreenSource ForSession(string? display, string? wayland, string? sessionType)
    {
        if (!string.IsNullOrEmpty(wayland) || string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase))
            return ScreenSource.Unsupported("Screen capture requires a local X11 session. Attach a Wayland screenshot manually.");
        var local = LocalAddress(display);
        if (local is null)
            return ScreenSource.Unsupported("No supported local X11 display is available.");
        return new(ScreenCaptureScope.X11Screen, token =>
        {
            token.ThrowIfCancellationRequested();
            var connection = xcb_connect(local, out var screen);
            return ReadConnection(connection, screen, token);
        });
    }

    // Only permit local display numbers. Force libxcb's Unix transport to avoid remote
    // display strings and protocol fallback. No address is accepted from a tool or chat.
    internal static string? LocalAddress(string? display)
    {
        if (string.IsNullOrEmpty(display) || display.Length > 24)
            return null;
        if (display.StartsWith("unix/", StringComparison.Ordinal))
            display = display[5..];
        else if (display.StartsWith("unix:", StringComparison.Ordinal))
            display = display[4..];
        if (!display.StartsWith(':'))
            return null;
        var parts = display[1..].Split('.');
        if (parts.Length is < 1 or > 2 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit))
            || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return null;
        byte index = 0;
        if (parts.Length == 2 && !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out index))
            return null;
        return FormattableString.Invariant($"unix/:{number}.{index}");
    }

    // Own a fresh dedicated connection. Never issue capture requests on the host's UI connection.
    internal static ScreenPixels ReadConnection(nint connection, int screenIndex, CancellationToken token)
    {
        if (connection == 0)
            throw Unavailable();
        try
        {
            token.ThrowIfCancellationRequested();
            if (xcb_connection_has_error(connection) != 0)
                throw Unavailable();
            var setup = xcb_get_setup(connection);
            if (setup == 0 || Marshal.ReadByte(setup, 30) != 0) // X11 image byte order must be LSBFirst.
                throw Unavailable();
            var screens = xcb_setup_roots_iterator(setup);
            if (screenIndex < 0 || screenIndex >= screens.Remaining)
                throw Unavailable();
            for (var index = 0; index < screenIndex; index++)
                xcb_screen_next(ref screens);
            var screen = Marshal.PtrToStructure<Screen>(screens.Data);
            if (screen.Depth is not (24 or 32) || !SupportedFormat(setup, screen.Depth) ||
                !TrueColor(screens.Data, screen))
                throw new PlatformNotSupportedException("The X11 display needs a 24- or 32-bit TrueColor visual.");
            ScreenPixels.ValidateDimensions(screen.Width, screen.Height);
            token.ThrowIfCancellationRequested();
            return ReadImage(connection, screen, token);
        }
        finally
        {
            xcb_disconnect(connection);
        }
    }

    private static ScreenPixels ReadImage(nint connection, Screen screen, CancellationToken token)
    {
        const byte zPixmap = 2;
        var cookie = xcb_get_image(connection, zPixmap, screen.Root, 0, 0, screen.Width, screen.Height, uint.MaxValue);
        if (cookie.Sequence == 0 || xcb_flush(connection) <= 0)
            throw Unavailable();
        nint reply = 0, error = 0, address = 0;
        var size = screen.Width * screen.Height * 4;
        try
        {
            while (xcb_poll_for_reply(connection, cookie.Sequence, out reply, out error) == 0)
            {
                if (xcb_connection_has_error(connection) != 0)
                    throw Unavailable();
                if (token.WaitHandle.WaitOne(8))
                    token.ThrowIfCancellationRequested();
            }
            if (error != 0 || reply == 0 || Marshal.ReadByte(reply) != 1 ||
                Marshal.ReadByte(reply, 1) != screen.Depth || Marshal.ReadInt32(reply, 4) != size / 4 ||
                (uint)Marshal.ReadInt32(reply, 8) != screen.Visual || xcb_get_image_data_length(reply) != size)
                throw Unavailable();
            address = xcb_get_image_data(reply);
            if (address == 0)
                throw Unavailable();
            token.ThrowIfCancellationRequested();
            var pixels = new ScreenPixels(screen.Width, screen.Height);
            try
            {
                Marshal.Copy(address, pixels.Data, 0, size);
                return pixels;
            }
            catch
            {
                pixels.Dispose();
                throw;
            }
        }
        finally
        {
            if (address != 0)
                memset(address, 0, (nuint)size);
            if (reply != 0)
                free(reply);
            if (error != 0)
                free(error);
        }
    }

    private static bool SupportedFormat(nint setup, byte depth)
    {
        for (var iter = xcb_setup_pixmap_formats_iterator(setup); iter.Remaining > 0; xcb_format_next(ref iter))
        {
            if (Marshal.ReadByte(iter.Data) == depth)
                return Marshal.ReadByte(iter.Data, 1) == 32 && Marshal.ReadByte(iter.Data, 2) is 8 or 16 or 32;
        }
        return false;
    }

    private static bool TrueColor(nint address, Screen screen)
    {
        for (var depth = xcb_screen_allowed_depths_iterator(address); depth.Remaining > 0; xcb_depth_next(ref depth))
        {
            if (Marshal.ReadByte(depth.Data) != screen.Depth)
                continue;
            for (var visual = xcb_depth_visuals_iterator(depth.Data); visual.Remaining > 0; xcb_visualtype_next(ref visual))
            {
                var data = visual.Data;
                if ((uint)Marshal.ReadInt32(data) == screen.Visual)
                    return Marshal.ReadByte(data, 4) == 4 && Marshal.ReadInt32(data, 8) == 0xff0000 &&
                        Marshal.ReadInt32(data, 12) == 0xff00 && Marshal.ReadInt32(data, 16) == 0xff;
            }
        }
        return false;
    }

    private static InvalidOperationException Unavailable() =>
        new("The local X11 display could not provide a complete screenshot.");

    [StructLayout(LayoutKind.Sequential)]
    private struct Iterator
    {
        public nint Data;
        public int Remaining;
        public int Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Cookie
    {
        public uint Sequence;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Screen
    {
        [FieldOffset(0)] public uint Root;
        [FieldOffset(20)] public ushort Width;
        [FieldOffset(22)] public ushort Height;
        [FieldOffset(32)] public uint Visual;
        [FieldOffset(38)] public byte Depth;
    }

    [DllImport(Xcb)] private static extern nint xcb_connect(string displayName, out int screen);
    [DllImport(Xcb)] private static extern int xcb_connection_has_error(nint connection);
    [DllImport(Xcb)] private static extern nint xcb_get_setup(nint connection);
    [DllImport(Xcb)] private static extern Iterator xcb_setup_roots_iterator(nint setup);
    [DllImport(Xcb)] private static extern void xcb_screen_next(ref Iterator iter);
    [DllImport(Xcb)] private static extern Iterator xcb_setup_pixmap_formats_iterator(nint setup);
    [DllImport(Xcb)] private static extern void xcb_format_next(ref Iterator iter);
    [DllImport(Xcb)] private static extern Iterator xcb_screen_allowed_depths_iterator(nint screen);
    [DllImport(Xcb)] private static extern void xcb_depth_next(ref Iterator iter);
    [DllImport(Xcb)] private static extern Iterator xcb_depth_visuals_iterator(nint depth);
    [DllImport(Xcb)] private static extern void xcb_visualtype_next(ref Iterator iter);
    [DllImport(Xcb)] private static extern int xcb_flush(nint connection);
    [DllImport(Xcb)] private static extern void xcb_disconnect(nint connection);
    [DllImport(Xcb)] private static extern int xcb_poll_for_reply(nint connection, uint sequence, out nint reply, out nint error);
    [DllImport(Xcb)] private static extern nint xcb_get_image_data(nint reply);
    [DllImport(Xcb)] private static extern int xcb_get_image_data_length(nint reply);

    [DllImport(Xcb)]
    private static extern Cookie xcb_get_image(nint connection, byte format, uint drawable, short x, short y,
        ushort width, ushort height, uint planeMask);

    [DllImport("libc")] private static extern void free(nint memory);
    [DllImport("libc")] private static extern nint memset(nint address, int value, nuint count);
}
