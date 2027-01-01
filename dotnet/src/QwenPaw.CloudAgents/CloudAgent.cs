using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Web;

[assembly: InternalsVisibleTo("QwenPaw.CloudAgents.Tests")]

namespace QwenPaw.CloudAgents;

public enum CloudAuth { None, Bearer, ApiKey, Gateway }

/// <summary>Owner-selected registration. Only the name of a dedicated token variable is stored.</summary>
public sealed record CloudAgent(string Alias, string Url, CloudAuth Auth = CloudAuth.None,
    string? KeyVariable = null, int TimeoutSeconds = 60, bool Streaming = true)
{
    [JsonIgnore]
    public string RpcUrl => Auth == CloudAuth.Gateway && !Url.TrimEnd('/').EndsWith("/rpc", StringComparison.Ordinal)
        ? Url.TrimEnd('/') + "/rpc" : Url.TrimEnd('/');

    internal string DiscoveryUrl => Url + "/.well-known/agent-card.json";

    public CloudAgent Validate()
    {
        if (string.IsNullOrEmpty(Alias) || Alias.Length > 64 || !char.IsLetterOrDigit(Alias[0]) ||
            Alias.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Choose a short alias with letters, digits, dots, hyphens or underscores.");
        if (!Enum.IsDefined(Auth))
            throw new ArgumentOutOfRangeException(nameof(Auth));
        if (TimeoutSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(TimeoutSeconds));
        if (Auth == CloudAuth.None ? KeyVariable != null : !Dedicated(KeyVariable))
            throw new ArgumentException("Use a dedicated bearer variable for authentication and omit it for anonymous access.");

        return this with { Url = Auth == CloudAuth.Gateway ? GatewayBase(Url) : Endpoint(Url, false) };
    }

    internal static string GatewayBase(string url)
    {
        string endpoint = Endpoint(url, true);
        if (endpoint.EndsWith("/rpc/rpc", StringComparison.Ordinal))
            throw BadUrl();
        return endpoint.EndsWith("/rpc", StringComparison.Ordinal) ? endpoint[..^4] : endpoint;
    }

    private static bool Dedicated(string? variable)
    {
        if (string.IsNullOrEmpty(variable) || variable.Length > 128 || char.IsAsciiDigit(variable[0]) ||
            variable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || ConnectorEnvironment.IsReserved(variable))
            return false;
        string key = variable.ToUpperInvariant();
        return !key.EndsWith("ACCESS_KEY_ID", StringComparison.Ordinal)
            && !key.EndsWith("ACCESS_KEY_SECRET", StringComparison.Ordinal)
            && !key.EndsWith("SECRET_ACCESS_KEY", StringComparison.Ordinal)
            && key is not ("PATH" or "HOME" or "USER" or "USERPROFILE" or "ALIBABA_CLOUD_SECURITY_TOKEN" or "ALICLOUD_SECURITY_TOKEN");
    }

    internal static string Endpoint(string value, bool gateway)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.HostNameType != UriHostNameType.Dns || !PublicNetwork.IsPublic(uri)
            || uri.IdnHost.EndsWith('.') || uri.IdnHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw BadUrl();

        string host = uri.IdnHost.ToLowerInvariant();
        if (gateway && !host.EndsWith(".aliyuncs.com", StringComparison.Ordinal))
            throw BadUrl();
        string root = "https://" + host;
        if (!value.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw BadUrl();
        string path = value[root.Length..];
        if (path.Length > 0 && !path.StartsWith('/') || path.Contains("//", StringComparison.Ordinal) ||
            path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '-' or '_' or '~')) ||
            path.Split('/').Any(s => s is "." or ".."))
            throw BadUrl();
        return root + path.TrimEnd('/');
    }

    private static ArgumentException BadUrl() =>
        new("Choose a public HTTPS base URL with a plain path. Gateway mode requires an Alibaba Cloud endpoint.");
}

public sealed record CloudSkill(string Name, string Description);
public sealed record CloudInterface(string Url, string ProtocolBinding, string ProtocolVersion);
public sealed record CloudCapabilities(bool Streaming, bool PushNotifications);
public sealed record CloudAgentInfo(string Alias, string Url, CloudAuth Auth, string Status, string Name,
    string Description, string Version, IReadOnlyList<CloudSkill> Skills, IReadOnlyList<CloudInterface> Interfaces,
    CloudCapabilities Capabilities);

public sealed record CloudRequest(string AgentAlias, string Message, string? ContextId = null)
{
    public override string ToString() => "Cloud agent request";
}

public sealed record CloudApproval(string AgentId, string ChatId, string Alias, string RpcUrl, CloudAuth Auth,
    string Message, string? ContextId, bool Streaming)
{
    public override string ToString() => "Cloud agent approval";
}

/// <summary>Text is a cumulative, bounded preview. Replace the previous preview on each event.</summary>
public sealed record CloudProgress(string Kind, string TaskState, int EventCount, string Text)
{
    public override string ToString() => "Cloud agent progress";
}

public sealed record CloudResult(string ResponseText, string TaskId, string ContextId, string TaskState, int EventCount)
{
    public override string ToString() => "Cloud agent result";
}

public sealed class CloudAgentException : Exception
{
    internal CloudAgentException(string message) : base(message) { }
    internal static CloudAgentException Invalid() => new("Unexpected cloud agent response. Check the destination before retrying.");
    internal static CloudAgentException Limit() => new("The cloud agent response exceeded the configured safety limit.");
    internal static CloudAgentException Secret() => new("A cloud agent credential was missing, invalid or echoed.");
    internal static CloudAgentException Context() => new("Start a fresh context for this chat, agent and credential.");
}