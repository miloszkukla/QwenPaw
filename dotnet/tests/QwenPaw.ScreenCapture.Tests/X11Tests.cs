using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace QwenPaw.ScreenCapture.Tests;

[Collection("Capture gate")]
public class X11Tests
{
    [Theory]
    [InlineData(":7", "unix/:7.0")]
    [InlineData(":7.1", "unix/:7.1")]
    [InlineData("unix/:20", "unix/:20.0")]
    [InlineData("unix:3.2", "unix/:3.2")]
    public void NormalizesOnlyLocalUnixDisplayNumbers(string input, string expected)
    {
        Assert.Equal(expected, X11Capture.LocalAddress(input));
        var backend = X11Capture.ForSession(input, null, "x11");
        Assert.Equal(ScreenCaptureScope.X11Screen, backend.Scope);
        Assert.NotNull(backend.Read);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(":")]
    [InlineData(":0.")]
    [InlineData(":1.-1")]
    [InlineData(":65536.0")]
    [InlineData(":1.256")]
    [InlineData(":1.2.3")]
    [InlineData(":1\n")]
    [InlineData(":1\u0000")]
    [InlineData("tcp/localhost:0")]
    [InlineData("localhost:10.0")]
    [InlineData("unix/host:0")]
    [InlineData("example.invalid:1")]
    [InlineData("/tmp/server:1")]
    public void InvalidOrRemoteSessionsHaveNoCaptureFunction(string? value)
    {
        Assert.Null(X11Capture.LocalAddress(value));
        var unavailable = X11Capture.ForSession(value, null, null);
        Assert.Null(unavailable.Read);
        Assert.NotNull(unavailable.UnavailableReason);
    }

    [Theory]
    [InlineData("wayland-0", null)]
    [InlineData(null, "wayland")]
    [InlineData("wayland-1", "x11")]
    public void XWaylandCannotSilentlyCaptureAnIncompleteDesktop(string? wayland, string? session)
    {
        var unavailable = X11Capture.ForSession(":1", wayland, session);
        Assert.Equal(ScreenCaptureScope.Unavailable, unavailable.Scope);
        Assert.Null(unavailable.Read);
        Assert.Contains("Wayland", unavailable.UnavailableReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IsolatedEmptyXvfbOwnsTheExactConnectionUsedForCapture()
    {
        const string executable = "/usr/bin/Xvfb";
        if (!OperatingSystem.IsLinux() || !File.Exists(executable))
        {
            Assert.Skip("The isolated display fixture requires /usr/bin/Xvfb on Linux.");
            return;
        }

        // No inherited DISPLAY, credentials, profile or clipboard. The server allocates its
        // own display number. Never try the ambient display, even if the child fails.
        var directory = Directory.CreateTempSubdirectory("capture-fixture-");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory.FullName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "-displayfd", "1", "-nolisten", "tcp", "-noreset",
                "-screen", "0", "64x48x24", "-screen", "1", "77x53x24"
            }
        };
        start.Environment.Clear();
        start.Environment["HOME"] = directory.FullName;
        start.Environment["XDG_RUNTIME_DIR"] = directory.FullName;
        start.Environment["PATH"] = "/usr/bin:/bin";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var server = new Process { StartInfo = start };
        var running = false;
        try
        {
            running = server.Start();
            Assert.True(running);
            var line = await server.StandardOutput.ReadLineAsync(limit.Token);
            Assert.True(ushort.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var number));
            Assert.False(server.HasExited);
            foreach (var (index, width, height) in new[] { (0, 64, 48), (1, 77, 53) })
            {
                var address = X11Capture.LocalAddress(FormattableString.Invariant($":{number}.{index}"));
                Assert.NotNull(address);
                var fixture = new ScreenSource(ScreenCaptureScope.X11Screen,
                    token => ReadPrivateDisplay(address, server, index, token));
                var service = new ScreenCaptureService(fixture, TimeSpan.FromSeconds(5));
                using var captured = await service.CaptureAsync(userInitiated: true, cancellationToken: limit.Token);
                Assert.Equal(width, captured.OriginalWidth);
                Assert.Equal(height, captured.OriginalHeight);
                using var stream = captured.OpenPng();
                using var preview = SKBitmap.Decode(stream);
                Assert.NotNull(preview);
                Assert.Equal(width, preview.Width);
                Assert.Equal(height, preview.Height);
                Assert.Equal(SKColors.Black, preview.GetPixel(0, 0));
            }
            Assert.Empty(directory.EnumerateFiles("*.png", SearchOption.AllDirectories));
        }
        finally
        {
            if (running && !server.HasExited)
            {
                // Graceful shutdown lets Xvfb remove its own socket and display lock.
                kill(server.Id, 15);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await server.WaitForExitAsync(stop.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!server.HasExited)
                        server.Kill(entireProcessTree: true);
                    await server.WaitForExitAsync(CancellationToken.None);
                }
            }
            directory.Delete(recursive: true);
        }
    }

    private static ScreenPixels ReadPrivateDisplay(string address, Process server, int expectedScreen, CancellationToken token)
    {
        Assert.False(server.HasExited);
        // An explicitly empty auth record prevents libxcb from consulting the user's Xauthority.
        var empty = new Authorization();
        var connection = xcb_connect_to_display_with_auth_info(address, ref empty, out var index);
        try
        {
            Assert.NotEqual(0, connection);
            Assert.Equal(0, xcb_connection_has_error(connection));
            var length = (uint)Marshal.SizeOf<Peer>();
            const int socketLevel = 1, peerCredentials = 17;
            Assert.Equal(0, getsockopt(xcb_get_file_descriptor(connection), socketLevel,
                peerCredentials, out var peer, ref length));
            Assert.Equal(server.Id, peer.Pid);
            Assert.False(server.HasExited);
            Assert.Equal(expectedScreen, index);
            var supplied = connection;
            connection = 0;
            return X11Capture.ReadConnection(supplied, index, token);
        }
        finally
        {
            if (connection != 0)
                xcb_disconnect(connection);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Authorization
    {
        public int NameLength;
        public nint Name;
        public int DataLength;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Peer
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [DllImport("libc")] private static extern int kill(int pid, int signal);
    [DllImport("libc")] private static extern int getsockopt(int fd, int level, int name, out Peer peer, ref uint length);
    [DllImport("libxcb.so.1")] private static extern int xcb_get_file_descriptor(nint connection);
    [DllImport("libxcb.so.1")] private static extern void xcb_disconnect(nint connection);
    [DllImport("libxcb.so.1")] private static extern int xcb_connection_has_error(nint connection);

    [DllImport("libxcb.so.1")]
    private static extern nint xcb_connect_to_display_with_auth_info(string address, ref Authorization auth, out int index);
}
