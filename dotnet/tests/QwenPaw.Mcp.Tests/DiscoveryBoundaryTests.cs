using System.Text.Json;
using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class DiscoveryBoundaryTests
{
    [Theory]
    [InlineData(true, "duplicate")]
    [InlineData(false, "duplicate")]
    [InlineData(true, "repeated")]
    [InlineData(false, "repeated")]
    [InlineData(true, "oversized")]
    [InlineData(false, "oversized")]
    [InlineData(true, "pages")]
    [InlineData(false, "pages")]
    [InlineData(true, "cursor")]
    [InlineData(false, "cursor")]
    [InlineData(true, "entries")]
    [InlineData(false, "entries")]
    public async Task InvalidDiscoveryNeverPublishesPartialOrPriorResults(bool prompts, string fault)
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var prompt = (await connection.DiscoverPromptsAsync())[1];
        var resource = (await connection.DiscoverResourcesAsync())[0];
        int pages = 0;
        peer.Reply = (method, _) =>
        {
            if (method != (prompts ? "prompts/list" : "resources/list"))
                return null;
            pages++;
            string id = fault == "duplicate" ? "same" : pages.ToString();
            string? next = fault switch
            {
                "duplicate" when pages == 2 => null,
                "repeated" => "again",
                "cursor" => new string('x', 4097),
                _ => "next-" + pages
            };
            string description = fault == "oversized" ? new string('猫', 6000) : "ok";
            int count = fault == "entries" ? 2049 : 1;
            return prompts
                ? new { prompts = Enumerable.Range(0, count).Select(i => new { name = id + "-" + i, description }), nextCursor = next }
                : new { resources = Enumerable.Range(0, count).Select(i => new { name = "Title", uri = "test://host/" + id + "-" + i, description }), nextCursor = next };
        };
        if (prompts)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverPromptsAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.GetPromptAsync(prompt));
            Assert.NotEmpty(await connection.ReadResourceAsync(resource));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverResourcesAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadResourceAsync(resource));
            Assert.NotEmpty((await connection.GetPromptAsync(prompt)).Messages);
        }
        Assert.Equal(fault switch { "pages" => 50, "duplicate" or "repeated" => 2, _ => 1 }, pages);
    }

    [Theory]
    [InlineData("../relative")]
    [InlineData("/tmp/document.md")]
    [InlineData("test://user@host/notes")]
    [InlineData("test://host/{template}")]
    [InlineData("test://host/line\nsecond")]
    [InlineData("test://host/\u202ename")]
    [InlineData("test://host/ text")]
    public async Task DiscoveryRejectsAmbiguousResourceIdentifiers(string uri)
    {
        var peer = new CatalogPeer
        {
            Reply = (method, _) => method == "resources/list"
                ? new { resources = new[] { new { uri, name = "display" } } } : null
        };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverResourcesAsync());
        Assert.DoesNotContain(peer.Requests, r => r.Method == "resources/read");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("line\nanother")]
    [InlineData("hidden\u200bprompt")]
    [InlineData(" leading")]
    public async Task DiscoveryRejectsUnsafePromptNames(string name)
    {
        var peer = new CatalogPeer
        {
            Reply = (method, _) => method == "prompts/list" ? new { prompts = new[] { new { name } } } : null
        };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverPromptsAsync());
        Assert.DoesNotContain(peer.Requests, r => r.Method == "prompts/get");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidPromptArgumentDeclarationsAreRejected(bool duplicate)
    {
        var arguments = Enumerable.Range(0, duplicate ? 2 : 65).Select(i => new { name = duplicate ? "arg" : "arg" + i });
        var peer = new CatalogPeer
        {
            Reply = (method, _) => method == "prompts/list"
                ? new { prompts = new[] { new { name = "label", arguments } } } : null
        };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverPromptsAsync());
    }

    [Fact]
    public async Task MetadataBudgetIncludesEntriesHiddenByTheAllowlist()
    {
        var entries = Enumerable.Range(0, 100).Select(i => new { name = "p" + i, description = new string('x', 12000) });
        var peer = new CatalogPeer
        {
            Reply = (method, _) => method == "prompts/list" ? new { prompts = entries } : null
        };
        var server = HttpPeer.Server with { AllowedPromptNames = ["p0"] };
        await using var connection = await McpConnection.ConnectAsync(server, new CatalogPolicy(), () => peer);
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverPromptsAsync());
    }
}
