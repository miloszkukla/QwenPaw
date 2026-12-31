using System.Collections.Immutable;
using ModelContextProtocol.Protocol;

namespace QwenPaw.Mcp;

public sealed partial class McpConnection
{
    private const int MaxCatalogEntries = 2048;
    private const int MaxPromptArguments = 64;
    private readonly Dictionary<string, McpResource> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, McpPrompt> _prompts = new(StringComparer.Ordinal);

    public bool SupportsTools => _client.ServerCapabilities.Tools is not null;
    public bool SupportsResources => _client.ServerCapabilities.Resources is not null;
    public bool SupportsPrompts => _client.ServerCapabilities.Prompts is not null;

    public Task<IReadOnlyList<McpResource>> DiscoverResourcesAsync(CancellationToken cancellationToken = default) =>
        DiscoverCatalogAsync<Resource, McpResource>(McpOperation.DiscoverResources, _resources, _server.AllowedResourceUris,
            static resource => resource.Uri, ProjectResource, async (cursor, token) =>
            {
                var response = await _client.ListResourcesAsync(new ListResourcesRequestParams { Cursor = cursor }, token);
                return (response.Resources, response.NextCursor);
            }, cancellationToken);

    public Task<IReadOnlyList<McpPrompt>> DiscoverPromptsAsync(CancellationToken cancellationToken = default) =>
        DiscoverCatalogAsync<Prompt, McpPrompt>(McpOperation.DiscoverPrompts, _prompts, _server.AllowedPromptNames,
            static prompt => prompt.Name, ProjectPrompt, async (cursor, token) =>
            {
                var response = await _client.ListPromptsAsync(new ListPromptsRequestParams { Cursor = cursor }, token);
                return (response.Prompts, response.NextCursor);
            }, cancellationToken);

    private async Task<IReadOnlyList<T>> DiscoverCatalogAsync<TWire, T>(
        McpOperation operation, Dictionary<string, T> catalog, ImmutableArray<string>? allowed,
        Func<T, string> key, Func<TWire, Budget, T> project,
        Func<string?, CancellationToken, Task<(IList<TWire> Items, string? Next)>> readPage,
        CancellationToken cancellationToken) where TWire : class where T : class
    {
        using var timeout = BeginOperation(cancellationToken);
        var token = timeout.Token;
        await _gate.WaitAsync(token);
        try
        {
            catalog.Clear();
            await AuthorizeAsync(_authorizer, new(_server, operation), token);
            if (allowed is { IsDefaultOrEmpty: true } ||
                (operation == McpOperation.DiscoverResources ? !SupportsResources : !SupportsPrompts))
                return Array.Empty<T>();

            using var bound = HttpBoundary?.LimitResponse();
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var permitted = allowed?.ToHashSet(StringComparer.Ordinal);
            var budget = new Budget();
            string? cursor = null;
            for (int page = 0; page < MaxPages; page++)
            {
                token.ThrowIfCancellationRequested();
                var (items, next) = await readPage(cursor, token);
                token.ThrowIfCancellationRequested();
                if (items == null || items.Count > MaxCatalogEntries - identifiers.Count)
                    throw new InvalidDataException("MCP returned an invalid or oversized catalog.");
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (item == null)
                        throw new InvalidDataException("MCP returned an empty catalog item.");
                    var selection = project(item, budget);
                    string id = key(selection);
                    if (!identifiers.Add(id))
                        throw new InvalidDataException("MCP returned an ambiguous discovery identity.");
                    if (permitted == null || permitted.Contains(id))
                        catalog.Add(id, selection);
                }
                if (string.IsNullOrEmpty(next))
                    return catalog.Values.ToList().AsReadOnly();
                cursor = budget.Identifier(next, 4096);
                if (!cursors.Add(cursor))
                    throw new InvalidDataException("MCP repeated a discovery cursor.");
            }
            throw new InvalidDataException("MCP discovery exceeded the page limit.");
        }
        catch
        {
            catalog.Clear();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static McpResource ProjectResource(Resource item, Budget budget)
    {
        if (item.Size < 0)
            throw new InvalidDataException("MCP returned a negative resource size.");
        return new(budget.ResourceUri(item.Uri), budget.Identifier(item.Name), budget.Metadata(item.Title, 2048),
            budget.Metadata(item.Description), budget.MimeType(item.MimeType), item.Size);
    }

    private static McpPrompt ProjectPrompt(Prompt item, Budget budget)
    {
        if (item.Arguments?.Count > MaxPromptArguments)
            throw new InvalidDataException("MCP advertised too many prompt arguments.");
        var declarations = new List<McpPromptArgument>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in item.Arguments ?? [])
        {
            if (argument == null || !names.Add(budget.Identifier(argument.Name)))
                throw new InvalidDataException("MCP advertised a missing or duplicate prompt argument.");
            declarations.Add(new(argument.Name, budget.Metadata(argument.Description), argument.Required == true,
                budget.Metadata(argument.Title, 2048)));
        }
        return new(budget.Identifier(item.Name), budget.Metadata(item.Title, 2048),
            budget.Metadata(item.Description), declarations.AsReadOnly());
    }
}
