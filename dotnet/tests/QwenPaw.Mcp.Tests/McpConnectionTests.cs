using System.Text.Json;
using ModelContextProtocol.Protocol;
using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class McpConnectionTests
{
    private sealed class Policy : IMcpAuthorizer
    {
        public McpOperation? Deny { get; set; }
        public List<McpTrustRequest> Requests { get; } = [];

        public ValueTask<bool> AuthorizeAsync(McpTrustRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return ValueTask.FromResult(request.Operation != Deny);
        }
    }

    private static JsonElement Arguments(string text = "hello") =>
        JsonSerializer.SerializeToElement(new { text, region = "north" });

    [Fact]
    public async Task StdioExecutesWithoutShellAndPassesOnlyDeclaredEnvironment()
    {
        var server = StdioPeer.Server() with
        {
            EnvironmentVariables = StdioPeer.Server().EnvironmentVariables.Add("QWENPAW_TEST_COPY", "PATH"),
            RequestTimeout = TimeSpan.FromSeconds(10)
        };
        await using var connection = await McpConnection.ConnectAsync(server, new Policy());
        Assert.Equal("2025-11-25", connection.ProtocolVersion);
        Assert.Equal("echo", Assert.Single(await connection.DiscoverAsync()).Name);
        var result = await connection.CallToolAsync("echo", Arguments("猫\nsecond line"));
        Assert.Equal("猫\nsecond line", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        var structured = result.StructuredContent!.Value;
        Assert.True(structured.GetProperty("mapped").GetBoolean());
        Assert.False(structured.GetProperty("inherited").GetBoolean());
    }

    [Fact]
    public async Task ModernHttpPagesToolsMapsWireNameAndReadsStreamingReply()
    {
        var peer = new HttpPeer();
        var policy = new Policy();
        var variable = "QWENPAW_MCP_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "offline");
        try
        {
            var server = HttpPeer.Server with
            {
                AllowedTools = ["echo"],
                BearerTokenEnvironmentVariable = variable,
                HeaderEnvironmentVariables = HttpPeer.Server.HeaderEnvironmentVariables.Add("X-Custom", variable)
            };
            await using var connection = await McpConnection.ConnectAsync(server, policy, () => peer);
            Assert.Equal("2026-07-28", connection.ProtocolVersion);
            var tool = Assert.Single(await connection.DiscoverAsync());
            Assert.Equal("echo", tool.Name);
            Assert.Equal("mcp__remote__echo", tool.ServerToolName);
            Assert.Equal("test tool", tool.Description);
            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
            Assert.True(tool.OutputSchema.HasValue);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("delete", Arguments()));
            var result = await connection.CallToolAsync(tool.Name, Arguments());
            Assert.Equal("hello", result.StructuredContent!.Value.GetProperty("text").GetString());
            Assert.False(result.IsError);
            Assert.Equal(tool.ServerToolName, peer.Call.GetProperty("name").GetString());
            Assert.Equal(tool.ServerToolName, peer.NameHeader);
            Assert.Equal("north", peer.RegionHeader);
            Assert.Equal("Bearer offline", peer.Authorization);
            Assert.Equal("offline", peer.CustomHeader);
            Assert.Equal(["server/discover", "tools/list", "tools/list", "tools/call"], peer.Methods);
            Assert.Equal([McpOperation.Connect, McpOperation.Discover, McpOperation.Call],
                policy.Requests.Select(r => r.Operation));
            var approval = policy.Requests.Last();
            Assert.Same(server, approval.Server);
            Assert.Same(tool, approval.Tool);
            Assert.True(JsonElement.DeepEquals(approval.Arguments!.Value, peer.Call.GetProperty("arguments")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
        Assert.True(peer.Disposed);
    }

    [Fact]
    public async Task LegacyHttpUsesSessionPreservesToolErrorAndTerminates()
    {
        var peer = new HttpPeer { Legacy = true };
        await using (var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new Policy(), () => peer))
        {
            Assert.Equal("2025-11-25", connection.ProtocolVersion);
            Assert.Equal(["echo", "delete"], (await connection.DiscoverAsync()).Select(t => t.Name));
            var result = await connection.CallToolAsync("echo", Arguments("error"));
            Assert.True(result.IsError);
            Assert.Equal("test-session", peer.Session);
            Assert.Contains("notifications/initialized", peer.Methods);
        }
        Assert.True(peer.Deleted);
        Assert.True(peer.Disposed);
    }

    [Fact]
    public async Task DeniedConnectionPrecedesCredentialLookupAndProcessCreation()
    {
        var policy = new Policy { Deny = McpOperation.Connect };
        var http = HttpPeer.Server with { BearerTokenEnvironmentVariable = Guid.NewGuid().ToString("N") };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => McpConnection.ConnectAsync(http, policy,
            () => throw new InvalidOperationException("Handler should not be created.")));
        var stdio = StdioPeer.Server() with { Command = Path.GetFullPath("missing-command") };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => McpConnection.ConnectAsync(stdio, policy));
    }

    [Fact]
    public async Task DeniedRequestsAndUnknownToolsNeverReachTransport()
    {
        var peer = new HttpPeer();
        var policy = new Policy();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("echo", Arguments()));
        policy.Deny = McpOperation.Discover;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.DiscoverAsync());
        Assert.Equal(["server/discover"], peer.Methods);

        policy.Deny = McpOperation.Call;
        await connection.DiscoverAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("echo", Arguments()));
        Assert.Equal("hello", policy.Requests.Last().Arguments!.Value.GetProperty("text").GetString());
        policy.Deny = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("Echo", Arguments()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            connection.CallToolAsync("echo", JsonSerializer.SerializeToElement(1)));
        Assert.DoesNotContain("tools/call", peer.Methods);
    }

    [Fact]
    public async Task EmptyAllowlistDisablesAllTools()
    {
        var peer = new HttpPeer();
        var server = HttpPeer.Server with { AllowedTools = [] };
        await using var connection = await McpConnection.ConnectAsync(server, new Policy(), () => peer);
        Assert.Empty(await connection.DiscoverAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("echo", Arguments()));
        Assert.DoesNotContain("tools/call", peer.Methods);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidDiscoveryInvalidatesPreviousCatalog(bool repeat)
    {
        var peer = new HttpPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new Policy(), () => peer);
        await connection.DiscoverAsync();
        peer.RepeatCursor = repeat;
        peer.Ambiguous = !repeat;
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.CallToolAsync("echo", Arguments()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationInterruptsInflightHttpOperation(bool discover)
    {
        var peer = new HttpPeer { BlockDiscovery = discover, BlockCall = !discover };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new Policy(), () => peer);
        using var cancel = new CancellationTokenSource();
        if (!discover)
            await connection.DiscoverAsync();
        Task operation = discover ? connection.DiscoverAsync(cancel.Token) :
            connection.CallToolAsync("echo", Arguments(), cancel.Token);
        await peer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PreCanceledConnectionDoesNotAskForTrust()
    {
        var policy = new Policy();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            McpConnection.ConnectAsync(StdioPeer.Server(), policy, new CancellationToken(true)));
        Assert.Empty(policy.Requests);
    }

    [Theory]
    [InlineData("http://mcp.invalid/tools")]
    [InlineData("https://user@mcp.invalid/tools")]
    [InlineData("file:///var/tmp/mcp")]
    public async Task UnsafeEndpointRejectedBeforeSending(string address)
    {
        var server = HttpPeer.Server with { Endpoint = new Uri(address) };
        await Assert.ThrowsAsync<ArgumentException>(() => McpConnection.ConnectAsync(server, new Policy(),
            () => throw new InvalidOperationException("Handler should not be created.")));
    }
}
