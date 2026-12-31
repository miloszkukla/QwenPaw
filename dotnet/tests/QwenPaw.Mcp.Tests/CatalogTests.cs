using System.Text.Json;
using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class CatalogTests
{
    private static readonly JsonElement Arguments = JsonElement.Parse("""{"topic":"微风","style":"short"}""");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryAndExplicitReadsUseExactReviewedSelections(bool streaming)
    {
        var peer = new CatalogPeer { StreamResults = streaming };
        var policy = new CatalogPolicy();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        Assert.True(connection.SupportsResources);
        Assert.True(connection.SupportsPrompts);
        var resources = await connection.DiscoverResourcesAsync();
        Assert.Equal([CatalogPeer.FirstUri, CatalogPeer.SecondUri], resources.Select(x => x.Uri));
        var resource = resources[0];
        Assert.Equal("First", resource.Title);
        Assert.Equal("Notes", resource.Name);
        Assert.Equal(25, resource.Size);
        Assert.Equal("text/plain", resource.MimeType);
        Assert.Equal("page-2", peer.Requests.Last().Parameters.GetProperty("cursor").GetString());
        var prompts = await connection.DiscoverPromptsAsync();
        Assert.Equal(["summarize", "blank"], prompts.Select(x => x.Name));
        var prompt = prompts[0];
        Assert.Equal("Review", prompt.Title);
        Assert.True(prompt.Arguments[0].Required);
        Assert.False(prompt.Arguments[1].Required);
        Assert.Equal("topic", prompt.Arguments[0].Name);
        Assert.Empty(prompts[1].Arguments);

        var data = await connection.ReadResourceAsync(resource);
        Assert.Same(resource, policy.Requests.Last().Resource);
        Assert.Equal(CatalogPeer.FirstUri, peer.Requests.Last().Parameters.GetProperty("uri").GetString());
        Assert.Equal(2, data.Count);
        Assert.Equal("Local fixture 猫", data[0].Text);
        Assert.Equal("AQID", data[1].Base64);
        Assert.Null(data[1].Text);
        Assert.All(data, item => Assert.Equal(resource.Uri, item.Uri));

        var result = await connection.GetPromptAsync(prompt, Arguments);
        Assert.Equal("A prompt for inspection", result.Description);
        Assert.Equal(["text", "image", "audio", "resource", "resource_link"], result.Messages.Select(x => x.Type));
        Assert.Equal("微风", result.Messages[0].Text);
        Assert.Equal("assistant", result.Messages[1].Role);
        Assert.Equal("AQID", result.Messages[1].Base64);
        Assert.Equal("image/png", result.Messages[1].MimeType);
        Assert.Equal("BAU=", result.Messages[2].Base64);
        Assert.Equal("Embedded", result.Messages[3].Text);
        Assert.Equal(CatalogPeer.SecondUri, result.Messages[4].Uri);
        Assert.Equal("Link", result.Messages[4].Name);
        Assert.Same(prompt, policy.Requests.Last().Prompt);
        Assert.Same(HttpPeer.Server, policy.Requests.Last().Server);
        Assert.True(JsonElement.DeepEquals(policy.Requests.Last().Arguments!.Value,
            peer.Requests.Last().Parameters.GetProperty("arguments")));
        Assert.Equal([McpOperation.Connect, McpOperation.DiscoverResources, McpOperation.DiscoverPrompts,
            McpOperation.ReadResource, McpOperation.GetPrompt], policy.Requests.Select(x => x.Operation));
        Assert.Equal(["server/discover", "resources/list", "resources/list", "prompts/list",
            "prompts/list", "resources/read", "prompts/get"], peer.Requests.Select(x => x.Method));
    }

    [Fact]
    public async Task StandardIoSupportsBothCatalogsAndExistingToolsInOneSession()
    {
        await using var connection = await McpConnection.ConnectAsync(StdioPeer.Server(), new CatalogPolicy());
        var tool = Assert.Single(await connection.DiscoverAsync());
        var resources = await connection.DiscoverResourcesAsync();
        var prompts = await connection.DiscoverPromptsAsync();
        Assert.Equal("Local fixture 猫", (await connection.ReadResourceAsync(resources[1]))[0].Text);
        Assert.Equal("none", (await connection.GetPromptAsync(prompts[1])).Messages[0].Text);
        Assert.Equal("微风", (await connection.GetPromptAsync(prompts[0], Arguments)).Messages[0].Text);
        var reply = await connection.CallToolAsync(tool.Name, JsonElement.Parse("""{"text":"still usable"}"""));
        Assert.Single(reply.Content);
    }

    [Fact]
    public async Task UnsupportedCapabilitiesNeverReceiveCatalogRequests()
    {
        var peer = new HttpPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        Assert.False(connection.SupportsPrompts);
        Assert.False(connection.SupportsResources);
        Assert.Empty(await connection.DiscoverResourcesAsync());
        Assert.Empty(await connection.DiscoverPromptsAsync());
        Assert.Equal(["server/discover"], peer.Methods);
    }

    [Fact]
    public async Task AllowListsAreExactAndEmptyListsDisableDiscoveryTraffic()
    {
        var peer = new CatalogPeer();
        var server = HttpPeer.Server with
        {
            AllowedResourceUris = [CatalogPeer.FirstUri.ToLowerInvariant(), CatalogPeer.SecondUri],
            AllowedPromptNames = ["Summarize", CatalogPeer.SecondPrompt]
        };
        await using var connection = await McpConnection.ConnectAsync(server, new CatalogPolicy(), () => peer);
        Assert.Equal(CatalogPeer.SecondUri, Assert.Single(await connection.DiscoverResourcesAsync()).Uri);
        Assert.Equal(CatalogPeer.SecondPrompt, Assert.Single(await connection.DiscoverPromptsAsync()).Name);

        var empty = new CatalogPeer();
        server = server with { AllowedResourceUris = [], AllowedPromptNames = [] };
        await using var disabled = await McpConnection.ConnectAsync(server, new CatalogPolicy(), () => empty);
        Assert.Empty(await disabled.DiscoverResourcesAsync());
        Assert.Empty(await disabled.DiscoverPromptsAsync());
        Assert.Single(empty.Requests);
    }

    [Fact]
    public async Task ClonesExpiredObjectsAndSelectionsFromAnotherSessionCannotBeRead()
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        await using var other = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => new CatalogPeer());
        var a = (await connection.DiscoverResourcesAsync())[0];
        var b = (await connection.DiscoverPromptsAsync())[0];
        var foreignResource = (await other.DiscoverResourcesAsync())[0];
        var foreignPrompt = (await other.DiscoverPromptsAsync())[0];
        Assert.Equal(a, foreignResource);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(a with { }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(b with { }, Arguments));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(foreignResource));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(foreignPrompt, Arguments));
        await connection.DiscoverResourcesAsync();
        await connection.DiscoverPromptsAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(a));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(b, Arguments));
        Assert.DoesNotContain(policy.Requests, x => x.Operation is McpOperation.ReadResource or McpOperation.GetPrompt);
        Assert.DoesNotContain(peer.Requests, x => x.Method is "resources/read" or "prompts/get");
    }

    [Fact]
    public async Task EveryReadHasItsOwnDecisionAndADeniedRefreshClearsItsCatalog()
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        var resource = (await connection.DiscoverResourcesAsync())[0];
        var prompt = (await connection.DiscoverPromptsAsync())[0];

        policy.Deny = McpOperation.ReadResource;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(resource));
        policy.Deny = McpOperation.GetPrompt;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(prompt, Arguments));
        Assert.DoesNotContain(peer.Requests, x => x.Method is "resources/read" or "prompts/get");
        policy.Deny = null;
        await connection.ReadResourceAsync(resource);
        await connection.GetPromptAsync(prompt, Arguments);
        Assert.Equal(2, policy.Requests.Count(x => x.Operation == McpOperation.GetPrompt));
        Assert.Equal(2, policy.Requests.Count(x => x.Operation == McpOperation.ReadResource));

        int before = peer.Requests.Count;
        policy.Deny = McpOperation.DiscoverResources;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.DiscoverResourcesAsync());
        policy.Deny = McpOperation.DiscoverPrompts;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.DiscoverPromptsAsync());
        policy.Deny = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(resource));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(prompt, Arguments));
        Assert.Equal(before, peer.Requests.Count);
    }
}
