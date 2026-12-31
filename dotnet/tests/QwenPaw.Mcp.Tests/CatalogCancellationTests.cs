using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class CatalogCancellationTests
{
    private static async Task<Func<CancellationToken, Task>> OperationAsync(McpConnection client, McpOperation operation)
    {
        switch (operation)
        {
            case McpOperation.DiscoverPrompts:
                return token => client.DiscoverPromptsAsync(token);
            case McpOperation.DiscoverResources:
                return token => client.DiscoverResourcesAsync(token);
            case McpOperation.GetPrompt:
                var prompt = (await client.DiscoverPromptsAsync())[1];
                return token => client.GetPromptAsync(prompt, cancellationToken: token);
            case McpOperation.ReadResource:
                var resource = (await client.DiscoverResourcesAsync())[0];
                return token => client.ReadResourceAsync(resource, token);
            default:
                throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData(McpOperation.DiscoverResources)]
    [InlineData(McpOperation.ReadResource)]
    [InlineData(McpOperation.DiscoverPrompts)]
    [InlineData(McpOperation.GetPrompt)]
    public async Task CancellationWhileWaitingForHostPreventsLaterDispatch(McpOperation operation)
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy { Pause = operation };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        var invoke = await OperationAsync(connection, operation);
        int before = peer.Requests.Count;
        using var source = new CancellationTokenSource();
        var pending = invoke(source.Token);
        await policy.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        policy.Continue.SetResult(true);
        Assert.Equal(before, peer.Requests.Count);
        policy.Pause = null;
        await invoke(default);
        Assert.True(peer.Requests.Count > before);
    }

    [Theory]
    [InlineData(McpOperation.DiscoverResources, "resources/list")]
    [InlineData(McpOperation.ReadResource, "resources/read")]
    [InlineData(McpOperation.DiscoverPrompts, "prompts/list")]
    [InlineData(McpOperation.GetPrompt, "prompts/get")]
    public async Task InflightTransportCancellationReleasesTheConnection(McpOperation operation, string method)
    {
        var peer = new CatalogPeer { BlockMethod = method };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var invoke = await OperationAsync(connection, operation);
        using var source = new CancellationTokenSource();
        var pending = invoke(source.Token);
        await peer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        peer.BlockMethod = null;
        await invoke(default).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ShutdownCancelsPendingAndQueuedOperations()
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy { Pause = McpOperation.ReadResource };
        var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        var resource = (await connection.DiscoverResourcesAsync())[0];
        var read = connection.ReadResourceAsync(resource);
        await policy.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = connection.DiscoverPromptsAsync();
        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.DiscoverPromptsAsync());
        Assert.DoesNotContain(policy.Requests, x => x.Operation == McpOperation.DiscoverPrompts);
        Assert.True(peer.Disposed);
        policy.Continue.SetResult(true);
    }

    [Fact]
    public async Task ConfiguredOperationTimeoutIncludesUserAuthorization()
    {
        var peer = new CatalogPeer();
        var server = HttpPeer.Server with { RequestTimeout = TimeSpan.FromSeconds(2) };
        var policy = new CatalogPolicy { Pause = McpOperation.GetPrompt };
        await using var connection = await McpConnection.ConnectAsync(server, policy, () => peer);
        var prompt = (await connection.DiscoverPromptsAsync())[1];
        var pending = connection.GetPromptAsync(prompt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        policy.Continue.SetResult(true);
        Assert.DoesNotContain(peer.Requests, x => x.Method == "prompts/get");
    }
}
