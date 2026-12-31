using System.Text.Json;

namespace QwenPaw.Acp;

/// <summary>A launch description supplied by the host. Arguments are separate values and environment entries are names.</summary>
public sealed record AcpLaunch(string Executable, string WorkingDirectory,
    IReadOnlyList<string>? Arguments = null, IReadOnlyList<string>? EnvironmentVariables = null);

public sealed record AcpCapabilities(string? AgentName, bool LoadSession, bool ListSessions, bool ResumeSession,
    bool CloseSession, bool Images, bool Audio, bool EmbeddedContext, IReadOnlyList<string> AuthenticationMethods);

public sealed record AcpSession(string SessionId, string? CurrentModelId, IReadOnlyList<string> Models, JsonElement Raw);
public sealed record AcpSessionInfo(string SessionId, string Cwd, string? Title, DateTimeOffset? UpdatedAt);
public sealed record AcpSessionPage(IReadOnlyList<AcpSessionInfo> Sessions, string? NextCursor);
public sealed record AcpPromptResult(string StopReason, JsonElement Raw);

public sealed record AcpUpdate(string SessionId, string Kind, string? Text, string? ToolCallId,
    string? Title, string? Status, JsonElement Raw);

public sealed record AcpOption(string OptionId, string Name, string Kind);
public sealed record AcpPermission(string SessionId, string ToolCallId, string? Title, string? Kind,
    JsonElement? RawInput, IReadOnlyList<AcpOption> Options);

public sealed class AcpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    internal static AcpException Invalid() => new(-32602, "Invalid ACP parameters.");
    internal static AcpException Missing() => new(-32601, "Method not supported.");
    internal static AcpException Session() => new(-32002, "Session unavailable.");
    internal static AcpException Busy() => new(-32003, "This session is busy.");
}

internal static class Wire
{
    internal static JsonElement Field(this JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    internal static string? Text(this JsonElement item, string key) =>
        item.Field(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static string Required(this JsonElement item, string key, int limit = 1024)
    {
        if (item.Text(key) is not { Length: > 0 } value || value.Length > limit || value.Any(char.IsControl))
            throw AcpException.Invalid();
        return value;
    }

    internal static bool Flag(this JsonElement item, string key) => item.Field(key).ValueKind == JsonValueKind.True;
    internal static bool HasObject(this JsonElement item, string key) => item.Field(key).ValueKind == JsonValueKind.Object;

    internal static IEnumerable<JsonElement> Items(this JsonElement item, string key) =>
        item.Field(key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string DirectoryPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw AcpException.Invalid();
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
