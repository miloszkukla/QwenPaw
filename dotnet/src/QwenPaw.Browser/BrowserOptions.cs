using System.Net;
using System.Net.Sockets;

namespace QwenPaw.Browser;

/// <summary>Trusted host settings. Neither browser executables nor origin grants are accepted in tool arguments.</summary>
public sealed record BrowserOptions(string? ExecutablePath = null, bool Headless = true,
    IReadOnlyList<string>? AllowedOrigins = null, int TimeoutSeconds = 30);

internal sealed class BrowserPolicy
{
    private readonly HashSet<string>? origins;
    internal BrowserOptions Options { get; }
    internal bool NumericOriginsOnly { get; }

    internal BrowserPolicy(BrowserOptions options)
    {
        if (options.TimeoutSeconds is < 1 or > 120)
            throw new ArgumentOutOfRangeException(nameof(options), "Choose a browser timeout of 1–120 seconds.");
        if (options.ExecutablePath != null && (!Path.IsPathFullyQualified(options.ExecutablePath) ||
            !File.Exists(options.ExecutablePath) || options.ExecutablePath.Any(char.IsControl)))
            throw new ArgumentException("Choose a local Chromium executable.", nameof(options));

        if (options.AllowedOrigins != null)
        {
            if (options.AllowedOrigins.Count is 0 or > 128)
                throw new ArgumentException("Configure between one and 128 exact browser origins.", nameof(options));
            origins = new HashSet<string>(StringComparer.Ordinal);
            bool numeric = true;
            foreach (string value in options.AllowedOrigins)
            {
                var uri = Parse(value);
                if (uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
                    throw new ArgumentException("Browser origin grants cannot contain paths, queries or fragments.");
                origins.Add(Origin(uri));
                numeric &= IPAddress.TryParse(uri.DnsSafeHost, out _);
            }
            NumericOriginsOnly = numeric;
        }
        Options = options with { AllowedOrigins = options.AllowedOrigins?.ToArray() };
    }

    internal bool Matches(BrowserPolicy other) =>
        Options.ExecutablePath == other.Options.ExecutablePath &&
        Options.Headless == other.Options.Headless &&
        Options.TimeoutSeconds == other.Options.TimeoutSeconds &&
        (origins == null ? other.origins == null : other.origins != null && origins.SetEquals(other.origins));

    private static Uri Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.Any(char.IsControl) ||
            value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.IdnHost.Length > 253 || uri.IdnHost.Contains('%'))
            throw new ArgumentException("Use an absolute HTTP or HTTPS URL without embedded credentials.");
        return uri;
    }

    private static string Origin(Uri uri) => $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";

    internal Uri Navigation(string url)
    {
        Uri uri = Parse(url);
        if (!Allows(uri))
            throw new UnauthorizedAccessException("This origin is outside the agent's browser policy.");
        return uri;
    }

    internal bool Allows(string url)
    {
        try { return Allows(Parse(url)); }
        catch (ArgumentException) { return false; }
    }

    private bool Allows(Uri uri)
    {
        if (origins != null)
            return origins.Contains(Origin(uri));

        string host = uri.IdnHost.TrimEnd('.');
        if (uri.IsLoopback || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!IPAddress.TryParse(uri.DnsSafeHost, out var address))
            return host.Contains('.');
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (address.GetAddressBytes()[0] & 0xE0) == 0x20;
        byte[] ip = address.GetAddressBytes();
        return ip[0] switch
        {
            0 or 10 or 127 or >= 224 => false,
            100 when ip[1] is >= 64 and <= 127 => false,
            169 when ip[1] == 254 => false,
            172 when ip[1] is >= 16 and <= 31 => false,
            192 when ip[1] is 0 or 168 => false,
            198 when ip[1] is 18 or 19 => false,
            _ => true
        };
    }
}
