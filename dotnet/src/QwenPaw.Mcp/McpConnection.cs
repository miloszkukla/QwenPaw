using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace QwenPaw.Mcp;

/// <summary>
/// A single server session. Discover before calling. Operations are serialized, so
/// authorization callbacks must not re-enter this connection.
/// </summary>
public sealed partial class McpConnection : IAsyncDisposable
{
    private const int MaxPages = 50;
    private readonly McpServer _server;
    private readonly IMcpAuthorizer _authorizer;
    private readonly McpClient _client;
    private readonly IAsyncDisposable? _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, (McpTool Description, McpClientTool Tool)> _tools = new(StringComparer.Ordinal);
    private int _disposed;
    private McpHttpBoundary? HttpBoundary { get; init; }

    private McpConnection(McpServer server, IMcpAuthorizer authorizer, McpClient client, IClientTransport transport)
    {
        _server = server;
        _authorizer = authorizer;
        _client = client;
        _transport = transport as IAsyncDisposable;
    }

    public string? ProtocolVersion => _client.NegotiatedProtocolVersion;

    public static Task<McpConnection> ConnectAsync(
        McpServer server, IMcpAuthorizer authorizer, CancellationToken cancellationToken = default) =>
        ConnectAsync(server, authorizer, null, cancellationToken);

    public static async Task<McpConnection> ConnectAsync(
        McpServer server, IMcpAuthorizer authorizer, Func<HttpMessageHandler>? handlerFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(authorizer);
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Name);
        if (server.RequestTimeout <= TimeSpan.Zero || server.RequestTimeout > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(server), "Specify a positive bounded MCP timeout.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(server.RequestTimeout);
        await AuthorizeAsync(authorizer, new(server, McpOperation.Connect), timeout.Token);

        // Creating a transport resolves credentials. Do this only after host approval.
        var boundary = server is StreamableHttpMcpServer ? new McpHttpBoundary() : null;
        var transport = McpTransports.Create(server, handlerFactory, boundary);
        try
        {
            var client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "QwenPaw", Version = typeof(McpConnection).Assembly.GetName().Version!.ToString() },
                InitializationTimeout = server.RequestTimeout
            }, cancellationToken: timeout.Token);
            return new McpConnection(server, authorizer, client, transport) { HttpBoundary = boundary };
        }
        catch
        {
            if (transport is IAsyncDisposable disposable)
                await disposable.DisposeAsync();
            throw;
        }
    }

    /// <summary>A failed refresh clears prior tools and never publishes a partial list.</summary>
    public async Task<IReadOnlyList<McpTool>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = BeginOperation(cancellationToken);
        var token = timeout.Token;
        await _gate.WaitAsync(token);
        try
        {
            _tools.Clear();
            await AuthorizeAsync(_authorizer, new(_server, McpOperation.Discover), token);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var prefix = $"mcp__{_server.Name}__";
            string? cursor = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var response = await _client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, token);
                foreach (var tool in response.Tools)
                {
                    var name = tool.Name.StartsWith(prefix, StringComparison.Ordinal)
                        ? tool.Name[prefix.Length..] : tool.Name;
                    if (_server.AllowedTools is { } allowed && !allowed.Contains(name, StringComparer.Ordinal))
                        continue;

                    var description = new McpTool(name, tool.Name, tool.Description, tool.InputSchema, tool.OutputSchema);
                    if (string.IsNullOrWhiteSpace(name) || !_tools.TryAdd(name, (description, new McpClientTool(_client, tool))))
                        throw new InvalidDataException("MCP advertised an empty or ambiguous tool name.");
                }

                cursor = response.NextCursor;
                if (string.IsNullOrEmpty(cursor))
                {
                    // The SDK's single-page API skips schema registration for Mcp-Param-* headers.
                    _client.ClearKnownTools();
                    _client.AddKnownTools(_tools.Values.Select(item => item.Tool.ProtocolTool));
                    return _tools.Values.Select(item => item.Description).ToArray();
                }
                if (!cursors.Add(cursor))
                    throw new InvalidDataException("MCP repeated a discovery cursor.");
            }
            throw new InvalidDataException("MCP tool discovery exceeded the page limit.");
        }
        catch
        {
            _tools.Clear();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Call a discovered name. The host sees the original wire name and exact argument snapshot.</summary>
    public async Task<CallToolResult> CallToolAsync(
        string name, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("MCP tool arguments must be a JSON object.", nameof(arguments));
        var snapshot = arguments.Clone();
        var values = snapshot.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
        using var timeout = BeginOperation(cancellationToken);
        var token = timeout.Token;
        await _gate.WaitAsync(token);
        try
        {
            if (!_tools.TryGetValue(name, out var item))
                throw new UnauthorizedAccessException("The tool is not in the enabled discovery results.");

            await AuthorizeAsync(_authorizer, new(_server, McpOperation.Call, item.Description, snapshot), token);
            return await item.Tool.CallAsync(values, cancellationToken: token);
        }
        finally
        {
            _gate.Release();
        }
    }

    private CancellationTokenSource BeginOperation(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        timeout.CancelAfter(_server.RequestTimeout);
        return timeout;
    }

    private static async Task AuthorizeAsync(IMcpAuthorizer authorizer, McpTrustRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!await authorizer.AuthorizeAsync(request, token).AsTask().WaitAsync(token))
            throw new UnauthorizedAccessException($"MCP {request.Operation} denied by host policy.");
        token.ThrowIfCancellationRequested();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _shutdown.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            _tools.Clear();
            _resources.Clear();
            _prompts.Clear();
            await _client.DisposeAsync();
        }
        finally
        {
            _gate.Release();
            _shutdown.Dispose();
            if (_transport is not null)
                await _transport.DisposeAsync();
        }
    }
}
