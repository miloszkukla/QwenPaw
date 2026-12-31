using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace QwenPaw.Mcp;

public sealed partial class McpConnection
{
    /// <summary>Read a concrete URI from this session's current discovery. No URI is opened locally.</summary>
    public async Task<IReadOnlyList<McpResourceContent>> ReadResourceAsync(
        McpResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        using var timeout = BeginOperation(cancellationToken);
        var token = timeout.Token;
        await _gate.WaitAsync(token);
        try
        {
            RequireCurrent(_resources, resource.Uri, resource);
            if (resource.Size > MaxContentBytes)
                throw new InvalidDataException("This resource advertises more than 1 MiB of data.");
            await AuthorizeAsync(_authorizer, new(_server, McpOperation.ReadResource) { Resource = resource }, token);
            using var bound = HttpBoundary?.LimitResponse();
            var result = await _client.ReadResourceAsync(new ReadResourceRequestParams { Uri = resource.Uri }, token);
            token.ThrowIfCancellationRequested();
            if (result.Contents == null || result.Contents.Count > MaxContentBlocks)
                throw new InvalidDataException("MCP returned an invalid resource content list.");
            var budget = new Budget();
            var contents = new List<McpResourceContent>();
            foreach (var item in result.Contents)
            {
                token.ThrowIfCancellationRequested();
                if (item?.Uri != resource.Uri)
                    throw new InvalidDataException("MCP returned a different resource than the authorized URI.");
                contents.Add(ProjectContents(item, budget));
            }
            return contents.AsReadOnly();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Fetch untrusted prompt messages for review. This does not send anything to a model.</summary>
    public async Task<McpPromptResult> GetPromptAsync(
        McpPrompt prompt, JsonElement? arguments = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        using var timeout = BeginOperation(cancellationToken);
        var token = timeout.Token;
        token.ThrowIfCancellationRequested();
        if (arguments is { } supplied && (supplied.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(supplied.GetRawText()) > MaxArgumentBytes))
            throw new ArgumentException("Supply an MCP prompt argument object of at most 64 KiB.", nameof(arguments));
        var snapshot = arguments?.Clone() ?? JsonElement.Parse("{}");
        await _gate.WaitAsync(token);
        try
        {
            RequireCurrent(_prompts, prompt.Name, prompt);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var argument in snapshot.EnumerateObject())
            {
                if (argument.Value.ValueKind != JsonValueKind.String ||
                    !prompt.Arguments.Any(x => x.Name == argument.Name) || !values.TryAdd(argument.Name, argument.Value))
                    throw new ArgumentException("Use each declared MCP argument once with a string value.", nameof(arguments));
            }
            if (prompt.Arguments.Any(x => x.Required && !values.ContainsKey(x.Name)))
                throw new ArgumentException("A required MCP prompt argument is missing.", nameof(arguments));

            var request = new McpTrustRequest(_server, McpOperation.GetPrompt, Arguments: snapshot) { Prompt = prompt };
            await AuthorizeAsync(_authorizer, request, token);
            using var bound = HttpBoundary?.LimitResponse();
            var result = await _client.GetPromptAsync(new GetPromptRequestParams
            {
                Name = prompt.Name, Arguments = values
            }, token);
            token.ThrowIfCancellationRequested();
            if (result.Messages == null || result.Messages.Count > MaxContentBlocks)
                throw new InvalidDataException("MCP returned an invalid prompt message list.");
            var budget = new Budget();
            string? description = budget.Metadata(result.Description);
            var messages = new List<McpPromptMessage>();
            foreach (var message in result.Messages)
            {
                token.ThrowIfCancellationRequested();
                messages.Add(ProjectMessage(message, budget));
            }
            return new(description, messages.AsReadOnly());
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void RequireCurrent<T>(Dictionary<string, T> catalog, string id, T selection) where T : class
    {
        // Equality of fields is insufficient. A copied or expired selection is not a discovery capability.
        if (string.IsNullOrEmpty(id) || !catalog.TryGetValue(id, out var current) || !ReferenceEquals(current, selection))
            throw new UnauthorizedAccessException("Select an item from this connection's current discovery.");
    }

    private static McpResourceContent ProjectContents(ResourceContents item, Budget budget)
    {
        string uri = budget.ResourceUri(item.Uri);
        string? mime = budget.MimeType(item.MimeType);
        return item switch
        {
            TextResourceContents text => new(uri, mime, budget.Text(text.Text), null),
            BlobResourceContents blob => new(uri, mime, null, budget.Binary(blob.Blob)),
            _ => throw new InvalidDataException("Unsupported MCP resource content.")
        };
    }

    private static McpPromptMessage ProjectMessage(PromptMessage message, Budget budget)
    {
        string role = message?.Role switch
        {
            Role.User => "user",
            Role.Assistant => "assistant",
            _ => throw new InvalidDataException("Invalid MCP prompt role.")
        };
        switch (message.Content)
        {
            case TextContentBlock text:
                return new(role, "text", budget.Text(text.Text));
            case ImageContentBlock image:
                return new(role, "image", MimeType: budget.Identifier(image.MimeType, 256), Base64: budget.Binary(image.Data));
            case AudioContentBlock audio:
                return new(role, "audio", MimeType: budget.Identifier(audio.MimeType, 256), Base64: budget.Binary(audio.Data));
            case EmbeddedResourceBlock { Resource: not null } embedded:
                var data = ProjectContents(embedded.Resource, budget);
                return new(role, "resource", data.Text, data.Uri, data.MimeType, data.Base64);
            case ResourceLinkBlock link when link.Size is null or >= 0:
                return new(role, "resource_link", Uri: budget.ResourceUri(link.Uri), MimeType: budget.MimeType(link.MimeType),
                    Name: budget.Identifier(link.Name), Title: budget.Metadata(link.Title, 2048),
                    Description: budget.Metadata(link.Description), Size: link.Size);
            default:
                throw new InvalidDataException("Unsupported MCP prompt content.");
        }
    }
}
