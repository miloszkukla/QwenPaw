using System.Runtime.CompilerServices;
using ModelContextProtocol.Client;

[assembly: InternalsVisibleTo("QwenPaw.Mcp.Tests")]

namespace QwenPaw.Mcp;

internal static class McpTransports
{
    internal static IClientTransport Create(McpServer server, Func<HttpMessageHandler>? handlerFactory,
        McpHttpBoundary? boundary = null) =>
        server switch
        {
            StdioMcpServer stdio => CreateStdio(stdio),
            StreamableHttpMcpServer http => CreateHttp(http, handlerFactory, boundary),
            _ => throw new NotSupportedException("Unsupported MCP transport.")
        };

    private static StdioClientTransport CreateStdio(StdioMcpServer server)
    {
        if (!Path.IsPathFullyQualified(server.Command) || !Path.IsPathFullyQualified(server.WorkingDirectory))
            throw new ArgumentException("The MCP command and working directory must be absolute paths.");

        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (key, source) in server.EnvironmentVariables)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains('\0'))
                throw new ArgumentException("Invalid child environment variable name.");
            environment.Add(key, Resolve(source));
        }

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server.Name,
            Command = server.Command,
            Arguments = server.Arguments.ToArray(),
            WorkingDirectory = server.WorkingDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment
        });
    }

    private static HttpClientTransport CreateHttp(StreamableHttpMcpServer server, Func<HttpMessageHandler>? handlerFactory,
        McpHttpBoundary? boundary)
    {
        var uri = server.Endpoint;
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new ArgumentException("MCP requires HTTPS or loopback HTTP without userinfo or a fragment.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (server.BearerTokenEnvironmentVariable is { } variable)
            headers.Add("Authorization", "Bearer " + ResolveHeader(variable));

        foreach (var (name, source) in server.HeaderEnvironmentVariables)
        {
            // Reserve routing, framing and MCP protocol headers for the transport.
            if (!(name.StartsWith("X-", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Api-Key", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new ArgumentException("Only X-*, Api-Key or Authorization headers can be configured.");
            headers.Add(name, ResolveHeader(source));
        }

        var handler = handlerFactory?.Invoke() ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        if (boundary != null)
        {
            boundary.InnerHandler = handler;
            handler = boundary;
        }
        var client = new HttpClient(handler) { Timeout = server.RequestTimeout };
        try
        {
            return new HttpClientTransport(new HttpClientTransportOptions
            {
                Name = server.Name,
                Endpoint = uri,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                ConnectionTimeout = server.RequestTimeout,
                AdditionalHeaders = headers
            }, client, ownsHttpClient: true);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static string ResolveHeader(string variable)
    {
        var value = Resolve(variable);
        if (value.Any(c => c < ' ' || c > '~'))
            throw new InvalidOperationException("MCP header values must be printable ASCII.");
        return value;
    }

    private static string Resolve(string variable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variable);
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(value))
            throw new InvalidOperationException($"Missing MCP environment variable '{variable}'.");
        return value;
    }
}
