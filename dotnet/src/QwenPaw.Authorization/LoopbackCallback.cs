using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Authorization;

/// <summary>A single-use native-app redirect listener. No other paths or requests are forwarded.</summary>
internal sealed class LoopbackCallback : IDisposable
{
    private readonly TcpListener _listener;
    private readonly string _state;
    private readonly Uri _issuer;
    private readonly bool _requireIssuer;
    private readonly bool _router;
    internal Uri Address { get; }

    internal LoopbackCallback(OAuthContext context, OAuthServer server, string state)
    {
        _state = state;
        _issuer = server.Issuer;
        _requireIssuer = server.RequireIssuerResponse;
        _router = context.IsRouter;
        int port = context.Options.CallbackPort;
        try { _listener = Listen(IPAddress.Loopback, port); }
        catch (SocketException) when (Socket.OSSupportsIPv6)
        {
            _listener = Listen(IPAddress.IPv6Loopback, port);
        }
        // OpenRouter does not echo arbitrary state. Bind the random attempt to the callback path itself.
        string path = context.Options.CallbackPath;
        if (_router)
            path = path.TrimEnd('/') + "/" + state;
        Address = new Uri("http://" + _listener.LocalEndpoint + path);
    }

    internal LoopbackCallback(TcpListener listener, Uri issuer, Uri address, string state)
    {
        _listener = listener;
        _issuer = issuer;
        Address = address;
        _state = state;
    }

    internal static TcpListener Listen(IPAddress ip, int port)
    {
        var listener = new TcpListener(ip, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start(8);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    internal async Task<string> WaitAsync(CancellationToken token)
    {
        try
        {
            for (int attempt = 0; attempt < 32; attempt++)
            {
                using var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                string? code = null;
                bool denied = false;
                try
                {
                    using var stream = client.GetStream();
                    var fields = await RequestAsync(stream, deadline.Token).ConfigureAwait(false);
                    if (fields != null && Bound(fields))
                    {
                        denied = fields.ContainsKey("error");
                        if (!denied && fields.TryGetValue("code", out var value) && value.Length is > 0 and <= 4096 &&
                            value.All(c => c is >= '!' and <= '~'))
                            code = value;
                    }
                    await ReplyAsync(stream, code != null, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                }
                if (denied)
                    throw new OAuthException(OAuthFailure.Denied);
                if (code != null)
                    return code;
            }
            throw new OAuthException(OAuthFailure.Protocol);
        }
        finally
        {
            _listener.Stop();
        }
    }

    private bool Bound(Dictionary<string, string> fields)
    {
        if (fields.TryGetValue("state", out var received))
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(received), Encoding.ASCII.GetBytes(_state)))
                return false;
        }
        else if (!_router)
            return false;

        if (fields.TryGetValue("iss", out var issuer))
            return Uri.TryCreate(issuer, UriKind.Absolute, out var actual) && actual.AbsoluteUri == _issuer.AbsoluteUri;
        return !_requireIssuer;
    }

    private async Task<Dictionary<string, string>?> RequestAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] buffer = new byte[16384];
        int length = 0, end = -1;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0)
                return null;
            length += read;
            end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                break;
        }
        if (end < 0 || end + 4 != length || buffer.AsSpan(0, end).ContainsAnyInRange((byte)128, byte.MaxValue))
            return null;
        var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first is not ["GET", _, "HTTP/1.1"] || !first[1].StartsWith(Address.AbsolutePath + "?", StringComparison.Ordinal)
            || first[1].Contains('#') || lines.Length > 100)
            return null;
        int hosts = 0;
        foreach (var header in lines.Skip(1))
        {
            int split = header.IndexOf(':');
            if (split < 1 || header.Any(char.IsControl) || header[..split].Any(char.IsWhiteSpace))
                return null;
            string name = header[..split];
            string value = header[(split + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) && (++hosts != 1 || value != Address.Authority))
                return null;
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && value != "0")
                return null;
        }
        if (hosts != 1)
            return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in first[1][(Address.AbsolutePath.Length + 1)..].Split('&'))
        {
            var nameValue = pair.Split('=', 2);
            if (nameValue.Length != 2 || nameValue[0].Length == 0 ||
                !fields.TryAdd(WebUtility.UrlDecode(nameValue[0]), WebUtility.UrlDecode(nameValue[1])))
                return null;
        }
        return fields;
    }

    private static ValueTask ReplyAsync(NetworkStream stream, bool success, CancellationToken token)
    {
        string message = success ? "Authorization received. Return to QwenPaw." : "This sign-in response was not accepted.";
        string status = success ? "200 OK" : "400 Bad Request";
        string response = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: text/plain; charset=utf-8\r\n" +
            "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'\r\n" +
            $"X-Content-Type-Options: nosniff\r\nContent-Length: {message.Length}\r\n\r\n{message}";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
    }

    public void Dispose() => _listener.Dispose();
}
