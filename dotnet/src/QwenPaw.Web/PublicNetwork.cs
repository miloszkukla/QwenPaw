using System.Net;
using System.Net.Sockets;

namespace QwenPaw.Web;

internal static class PublicNetwork
{
    internal const int MaxBodyBytes = 2 * 1024 * 1024;
    internal static readonly HttpClient Client = new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    // Conservative exclusions from the IANA special-purpose registries, plus multicast,
    // a cloud platform virtual IP, and IPv6 transition and documentation ranges.
    private static readonly IPNetwork[] ExcludedV4 =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("168.63.129.16/32"), IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.31.196.0/24"), IPNetwork.Parse("192.52.193.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("192.175.48.0/24"), IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"), IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"), IPNetwork.Parse("240.0.0.0/4")
    ];
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] ExcludedV6 =
    [
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("2620:4f:8000::/48"), IPNetwork.Parse("3fff::/20")
    ];

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 64,
        MaxConnectionsPerServer = 8,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectCallback = ConnectAsync
    };

    internal static bool IsPublic(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsoluteUri.Length > 4096 ||
            uri.OriginalString.Contains('\\') || uri.OriginalString.Any(char.IsControl))
            return false;
        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
            return IsPublic(address);
        if (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.') || host.Contains(".."))
            return false;
        var suffix = host[(host.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return suffix is not ("localhost" or "local" or "localdomain" or "lan" or "home" or "arpa" or
                              "internal" or "onion" or "corp");
    }

    internal static bool IsPublic(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => !ExcludedV4.Any(range => range.Contains(address)),
        AddressFamily.InterNetworkV6 => address.ScopeId == 0 && GlobalV6.Contains(address) &&
                                       !ExcludedV6.Any(range => range.Contains(address)),
        _ => false
    };

    internal static async Task<IPEndPoint[]> ResolveAsync(DnsEndPoint origin,
        Func<string, CancellationToken, Task<IPAddress[]>> lookup, CancellationToken token)
    {
        if (origin.Port is not (80 or 443))
            throw new HttpRequestException("The destination port is unavailable.");
        var addresses = IPAddress.TryParse(origin.Host, out var literal)
            ? [literal]
            : await lookup(origin.Host, token).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublic(ip)))
            throw new HttpRequestException("The destination is outside the public web.");
        return addresses.Select(ip => new IPEndPoint(ip, origin.Port)).ToArray();
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        // Connect to the exact checked address. Passing the hostname to ConnectAsync would resolve it again.
        var targets = await ResolveAsync(context.DnsEndPoint, Dns.GetHostAddressesAsync, token).ConfigureAwait(false);
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(4));
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(target, attempt.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The public server did not accept a connection.");
    }

    internal static async Task<byte[]> ReadAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaxBodyBytes)
            throw new WebFailure("The web response exceeded 2 MiB.");
        if (content.Headers.ContentEncoding.Count > 0)
            throw new WebFailure("The web response uses an unsupported encoding.");
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            int read = await input.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
                return buffer.ToArray();
            if (buffer.Length + read > MaxBodyBytes)
                throw new WebFailure("The web response exceeded 2 MiB.");
            buffer.Write(chunk, 0, read);
        }
    }
}
