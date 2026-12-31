using System.Net.Sockets;
using System.Security.Cryptography;

namespace QwenPaw.Chrome;

/// <summary>Chrome launches the trusted CLI with the exact extension origin as its first argument.</summary>
public static class ChromeNativeHost
{
    public static async Task<int> RunAsync(string origin, Stream input, Stream output,
        CancellationToken cancellationToken = default)
    {
        if (origin != ChromePackage.ExtensionOrigin)
            return 1;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            var frame = await Task.Run(() => ChromeWire.ReadAsync(input, token), token)
                .WaitAsync(token).ConfigureAwait(false);
            frame.Require("type", "protocolVersion", "entryId", "tabId", "origin", "documentId", "code");
            var target = ChromeTarget.Parse(frame);
            using var socket = ChromeWire.LocalSocket();
            var key = ChromeWire.Decode(frame.Text("code"));
            try
            {
                await socket.ConnectAsync(ChromeWire.Endpoint(key), token).ConfigureAwait(false);
                using var handshake = new NetworkStream(socket, ownsSocket: false);
                await target.AuthenticateAsync(handshake, key, token).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
            using var pipe = new NetworkStream(socket, ownsSocket: false);
            var ack = await ChromeWire.ReadAsync(pipe, token).ConfigureAwait(false);
            if (ack.Text("type") != "hello_ack" || ack.Text("status") != "ok" ||
                ack.Number("protocolVersion") != ChromeWire.Version || ack.Text("entryId") != ChromePackage.ExtensionId)
                return 1;
            await ChromeWire.WriteAsync(output, ack, token).ConfigureAwait(false);
            return await RelayAsync(input, output, pipe, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ChromeWire.IsWireFailure(ex))
        {
            return cancellationToken.IsCancellationRequested ? 0 : 1;
        }
    }

    private static async Task<int> RelayAsync(Stream input, Stream output, Stream pipe, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(31));
        var stop = lifetime.Token;
        var inbound = Task.Run(() => ForwardAsync(input, pipe, stop), stop);
        var outbound = Task.Run(() => ForwardAsync(pipe, output, stop), stop);
        try
        {
            var done = await Task.WhenAny(inbound, outbound).WaitAsync(stop).ConfigureAwait(false);
            return await done.ConfigureAwait(false);
        }
        finally
        {
            // Console stdin can outlive the socket. Bound the join so Chrome always sees the helper exit.
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(inbound, outbound).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        }
    }

    private static async Task<int> ForwardAsync(Stream from, Stream to, CancellationToken token)
    {
        try
        {
            while (true)
                await ChromeWire.WriteAsync(to, await ChromeWire.ReadAsync(from, token).ConfigureAwait(false), token)
                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (ChromeWire.IsWireFailure(ex))
        {
            return ex is EndOfStreamException or OperationCanceledException ? 0 : 1;
        }
    }
}