using System.Net.Sockets;

namespace QwenPaw.Chrome;

/// <summary>One local pairing. The caller owns each accepted stream, even after the listener closes.</summary>
internal abstract class ChromeListener : IDisposable
{
    internal static ChromeListener Open(byte[] key) => OperatingSystem.IsWindows()
        ? new WindowsTabPipe(ChromeWire.LocalName(key))
        : new UnixListener(ChromeWire.Endpoint(key));

    internal abstract ValueTask<Stream> AcceptAsync(CancellationToken token);
    public abstract void Dispose();

    internal static async Task<Stream> ConnectAsync(byte[] key, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
            return await WindowsTabPipe.ConnectLocalAsync(ChromeWire.LocalName(key), token).ConfigureAwait(false);

        var socket = ChromeWire.LocalSocket();
        try
        {
            await socket.ConnectAsync(ChromeWire.Endpoint(key), token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private sealed class UnixListener : ChromeListener
    {
        private readonly Socket _listener = ChromeWire.LocalSocket();

        internal UnixListener(UnixDomainSocketEndPoint endpoint)
        {
            try
            {
                _listener.Bind(endpoint);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(endpoint.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                _listener.Listen(1);
            }
            catch { _listener.Dispose(); throw; }
        }

        internal override async ValueTask<Stream> AcceptAsync(CancellationToken token)
        {
            var socket = await _listener.AcceptAsync(token).ConfigureAwait(false);
            try { return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        }

        public override void Dispose() => _listener.Dispose();
    }
}
