using System.Collections.Immutable;
using System.Text.Json;

namespace QwenPaw.Mcp;

public abstract record McpServer(string Name)
{
    /// <summary>Null allows all discovered names. An empty list disables all tools.</summary>
    public ImmutableArray<string>? AllowedTools { get; init; }

    /// <summary>Exact identifiers, compared ordinally. Null exposes all discovered entries after host authorization.</summary>
    public ImmutableArray<string>? AllowedResourceUris { get; init; }
    public ImmutableArray<string>? AllowedPromptNames { get; init; }

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>Use an absolute executable path. Arguments are passed individually without a shell.</summary>
public sealed record StdioMcpServer(string Name, string Command, ImmutableArray<string> Arguments)
    : McpServer(Name)
{
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    /// <summary>Maps child variable names to host environment variable names. Nothing else is inherited.</summary>
    public ImmutableDictionary<string, string> EnvironmentVariables { get; init; }
        = ImmutableDictionary<string, string>.Empty;
}

public sealed record StreamableHttpMcpServer(string Name, Uri Endpoint) : McpServer(Name)
{
    public string? BearerTokenEnvironmentVariable { get; init; }

    /// <summary>Maps additional header names to host environment variable names.</summary>
    public ImmutableDictionary<string, string> HeaderEnvironmentVariables { get; init; }
        = ImmutableDictionary<string, string>.Empty;
}

public sealed record McpTool(
    string Name,
    string ServerToolName,
    string? Description,
    JsonElement InputSchema,
    JsonElement? OutputSchema);

public enum McpOperation
{
    Connect,
    Discover,
    Call,
    DiscoverResources,
    ReadResource,
    DiscoverPrompts,
    GetPrompt
}

public sealed record McpTrustRequest(
    McpServer Server,
    McpOperation Operation,
    McpTool? Tool = null,
    JsonElement? Arguments = null)
{
    public McpResource? Resource { get; init; }
    public McpPrompt? Prompt { get; init; }
}

/// <summary>Decide using trusted host state. Treat all server-supplied metadata as untrusted.</summary>
public interface IMcpAuthorizer
{
    ValueTask<bool> AuthorizeAsync(McpTrustRequest request, CancellationToken cancellationToken);
}
