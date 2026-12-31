namespace QwenPaw.Mcp;

/// <summary>Pass this exact discovery result back to its connection for a read.</summary>
public sealed record McpResource(
    string Uri, string Name, string? Title, string? Description, string? MimeType, long? Size);

public sealed record McpResourceContent(string Uri, string? MimeType, string? Text, string? Base64);

public sealed record McpPromptArgument(string Name, string? Description, bool Required, string? Title);

/// <summary>Parameter values are always provided by the caller in a separate request.</summary>
public sealed record McpPrompt(
    string Name, string? Title, string? Description, IReadOnlyList<McpPromptArgument> Arguments);

/// <summary>Untrusted display data. Roles and links never initiate chat operations or network requests.</summary>
public sealed record McpPromptMessage(
    string Role, string Type, string? Text = null, string? Uri = null, string? MimeType = null,
    string? Base64 = null, string? Name = null, string? Title = null, string? Description = null, long? Size = null);

public sealed record McpPromptResult(string? Description, IReadOnlyList<McpPromptMessage> Messages);
