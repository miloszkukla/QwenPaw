using System.Text.Json;

namespace QwenPaw.Plugins;

public sealed record PluginTool(
    string Name, string QualifiedName, string Description, string Schema,
    string Method, int TimeoutSeconds, bool Enabled = false);

public sealed record PluginInfo(
    string Id, string Name, string Version, string Description, string Type, string SourcePath,
    string Revision, bool Trusted, bool Enabled, bool Runnable, IReadOnlyList<PluginTool> Tools,
    IReadOnlyList<string> Capabilities, string? Backend, string? SdkVersion, string? Reason,
    IReadOnlyList<string> Secrets, string Author, bool Configured)
{
    internal string? Grant { get; init; }
}

public sealed record PluginIssue(string SourcePath, string Message);

public sealed record PluginDiscovery(IReadOnlyList<PluginInfo> Plugins, IReadOnlyList<PluginIssue> Issues);

/// <summary>Called after approval, only for the selected agent, plugin and declared secret.</summary>
public delegate ValueTask<string?> PluginSecretReader(
    string agentId, string pluginId, string name, CancellationToken cancellationToken);

/// <summary>Request received by a native tool worker. It has no ambient host services.</summary>
public sealed record PluginInvocation(
    string PluginId, string InstanceId, long Generation, string Name, string Method,
    JsonElement Arguments, JsonElement Config, string WorkspaceId, string SessionId, string ToolCallId);

public sealed record PluginResult(string Text, bool IsError = false);
