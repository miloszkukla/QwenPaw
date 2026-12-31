using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using QwenPaw.Web;

[assembly: InternalsVisibleTo("QwenPaw.Chrome.Tests")]

namespace QwenPaw.Chrome;

public enum ChromeState { Disabled, Pairing, Connected, Pending, Disconnected, Expired }

public sealed record ChromeStatus(ChromeState State, string? AgentId = null, string? ChatId = null,
    string? Origin = null, int? TabId = null, string? PendingAction = null, DateTimeOffset? ExpiresAt = null);

/// <summary>Show Code only to the owner, once. Never persist or send it to the agent.</summary>
public sealed class ChromePairing
{
    internal ChromePairing(string code, DateTimeOffset expiresAt) => (Code, ExpiresAt) = (code, expiresAt);

    [JsonIgnore]
    public string Code { get; }
    public DateTimeOffset ExpiresAt { get; }
    public override string ToString() => "Chrome pairing code (private)";
}

public sealed record ChromeOptions(string Origin, int PairingSeconds = 120, int ActionTimeoutSeconds = 45,
    int ShareSeconds = 600)
{
    public ChromeOptions Validate()
    {
        if (PairingSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(PairingSeconds));
        if (ActionTimeoutSeconds is < 1 or > 90)
            throw new ArgumentOutOfRangeException(nameof(ActionTimeoutSeconds));
        if (ShareSeconds is < 1 or > 1800)
            throw new ArgumentOutOfRangeException(nameof(ShareSeconds));

        if (string.IsNullOrEmpty(Origin) || Origin.Length > 270 || !Uri.TryCreate(Origin, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !PublicNetwork.IsPublic(uri) || uri.HostNameType != UriHostNameType.Dns
            || uri.IdnHost.EndsWith('.') || uri.IdnHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw InvalidOrigin();
        string value = "https://" + uri.IdnHost.ToLowerInvariant();
        if (!Origin.Equals(value, StringComparison.OrdinalIgnoreCase) &&
            !Origin.Equals(value + "/", StringComparison.OrdinalIgnoreCase))
            throw InvalidOrigin();
        return this with { Origin = value };
    }

    private static ArgumentException InvalidOrigin() =>
        new("Choose a single HTTPS origin on the default port, without credentials, path, query or fragment.");
}