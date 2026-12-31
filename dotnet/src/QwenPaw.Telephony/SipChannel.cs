using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

/// <summary>Authenticated SIP/TCP from a trusted local gateway. Media is disabled without speech callbacks.</summary>
public sealed class SipChannel : ITextChannel
{
    private readonly int _port;
    private readonly byte[] _bearer;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<ChannelTarget, Func<string, CancellationToken, Task<string>>> _routes = [];
    private readonly ConcurrentDictionary<string, byte> _calls = new(StringComparer.Ordinal);
    private volatile IPEndPoint? _endpoint;
    private int _running;
    private int _disposed;

    internal TelephonyAccess Access { get; }
    internal ISipSpeech? Speech { get; }
    public string Name => "sip";
    public IPEndPoint? LocalEndpoint => _endpoint;

    public SipChannel(TelephonyAccess access, int port = 5061, ISipSpeech? speech = null,
        string tokenVariable = "SIP_BRIDGE_TOKEN")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        Access = access ?? throw new ArgumentNullException(nameof(access));
        Speech = speech;
        _port = port;
        var token = TelephonySecrets.Get(tokenVariable);
        if (token.Length is < 32 or > 512 || token.Any(c => c is < '!' or > '~'))
            throw new InvalidOperationException("Use a strong SIP bridge token of 32–512 visible ASCII characters.");
        _bearer = SHA256.HashData(Encoding.ASCII.GetBytes("Bearer " + token));
    }

    internal bool Authenticated(string header) =>
        CryptographicOperations.FixedTimeEquals(_bearer, SHA256.HashData(Encoding.ASCII.GetBytes(header)));

    internal bool Reserve(string callId) => _calls.TryAdd(callId, 0);
    internal void Release(string callId) => _calls.TryRemove(callId, out _);

    internal ChannelTarget Bind(string line, Func<string, CancellationToken, Task<string>> send)
    {
        var target = new ChannelTarget(line, Guid.NewGuid().ToString("N"));
        if (!_routes.TryAdd(target, send)) throw new InvalidOperationException("Duplicate SIP route.");
        return target;
    }

    internal void Revoke(ChannelTarget target) => _routes.TryRemove(target, out _);

    public async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        Access.Authorize(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (SipPacket.Utf8.GetByteCount(text) > 65536) throw new ArgumentOutOfRangeException(nameof(text));
        if (!_routes.TryRemove(target, out var send))
            throw new UnauthorizedAccessException("Unknown, expired or completed SIP reply.");
        return [await send(text, cancellationToken)];
    }

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The SIP listener is already running.");
        using var listener = new TcpListener(IPAddress.Loopback, _port);
        List<Task> clients = [];
        try
        {
            listener.Start(16);
            _endpoint = (IPEndPoint)listener.LocalEndpoint;
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                clients.RemoveAll(task => task.IsCompleted);
                if (clients.Count >= 16) client.Dispose();
                else clients.Add(ServeAsync(client, handler, _endpoint.Port, ct));
            }
        }
        finally
        {
            _endpoint = null;
            listener.Stop();
            await lifetime.CancelAsync();
            await Task.WhenAll(clients);
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task ServeAsync(TcpClient client, IChannelHandler handler, int port, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint peer || !IPAddress.Loopback.Equals(peer.Address))
                    return;
                var stream = client.GetStream();
                await new SipConnection(this, handler, port, stream, stream, p => new SipMedia(p)).RunAsync(ct);
            }
            catch (Exception)
            {
                // A failed gateway or callback closes its connection. Never expose peer headers or message bodies.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        finally { _stop.Dispose(); }
    }
}
