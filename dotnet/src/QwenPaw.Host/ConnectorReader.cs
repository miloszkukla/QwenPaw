using System.Text.Json;
using QwenPaw.Mcp;

namespace QwenPaw.Host;

/// <summary>User-selected catalog reads only. No raw tool calls or automatic chat injection.</summary>
public sealed class ConnectorReader
{
    private readonly McpConnection _client;
    internal ConnectorReader(McpConnection client) => _client = client;

    public bool SupportsResources => _client.SupportsResources;
    public bool SupportsPrompts => _client.SupportsPrompts;

    public Task<IReadOnlyList<McpResource>> ResourcesAsync(CancellationToken token) =>
        _client.DiscoverResourcesAsync(token);

    public Task<IReadOnlyList<McpPrompt>> PromptsAsync(CancellationToken token) =>
        _client.DiscoverPromptsAsync(token);

    public Task<IReadOnlyList<McpResourceContent>> ReadAsync(McpResource resource, CancellationToken token) =>
        _client.ReadResourceAsync(resource, token);

    public Task<McpPromptResult> PromptAsync(McpPrompt prompt, JsonElement? arguments, CancellationToken token) =>
        _client.GetPromptAsync(prompt, arguments, token);
}
