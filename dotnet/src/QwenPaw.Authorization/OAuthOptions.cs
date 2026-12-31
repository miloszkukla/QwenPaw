using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("QwenPaw.Authorization.Tests")]

namespace QwenPaw.Authorization;

public enum OAuthPurpose { Provider, Mcp, OpenRouter }

/// <summary>Stable host identity. Advance SourceRevision whenever the trusted account or source changes.</summary>
public sealed record OAuthKey(string AgentId, string SourceId, Uri Resource, OAuthPurpose Purpose, long SourceRevision = 0)
{
    public string StableId => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new object[] { "qwenpaw.oauth.v1", AgentId, SourceId, Resource.AbsoluteUri, (int)Purpose, SourceRevision })));
}

/// <summary>Trusted public client metadata. Set SupportsS256 only after verifying the server advertises S256.</summary>
public sealed record OAuthServer(Uri Issuer, Uri TokenEndpoint, Uri? AuthorizationEndpoint = null,
    Uri? DeviceAuthorizationEndpoint = null, Uri? RegistrationEndpoint = null, bool SupportsS256 = false,
    bool RequireIssuerResponse = false, Uri? VerificationOrigin = null);

public sealed record OAuthOptions(OAuthKey Key, OAuthServer? Server = null, string? ClientId = null, string? Scope = null,
    Uri? TrustedIssuer = null, bool AllowDynamicRegistration = false, bool DevicePkce = false,
    bool IncludeResource = false, string CallbackPath = "/oauth/callback", int CallbackPort = 0, int TimeoutSeconds = 600)
{
    public static OAuthOptions OpenRouter(string agentId, string sourceId = "openrouter", long sourceRevision = 0) =>
        new(new OAuthKey(agentId, sourceId, new("https://openrouter.ai/api/v1"), OAuthPurpose.OpenRouter, sourceRevision));

    public static OAuthOptions Mcp(string agentId, string sourceId, Uri resource, string? clientId = null,
        string? scope = null, Uri? trustedIssuer = null, bool allowDynamicRegistration = false, long sourceRevision = 0) =>
        new(new(agentId, sourceId, resource, OAuthPurpose.Mcp, sourceRevision), ClientId: clientId, Scope: scope,
            TrustedIssuer: trustedIssuer, AllowDynamicRegistration: allowDynamicRegistration);
}

public sealed record OAuthStatus(bool Authorized, DateTimeOffset? ExpiresAt, bool CanRefresh, string? Scope);

public sealed record DevicePrompt(Uri VerificationUri, [property: JsonIgnore] string UserCode,
    [property: JsonIgnore] Uri? VerificationUriComplete, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "Device authorization prompt (private)";
}

public enum OAuthFailure
{
    Configuration, UnsafeEndpoint, Discovery, Registration, Unsupported, Denied, Expired, Protocol, Transport,
    Changed, SignInRequired, Storage
}

/// <summary>A bounded, user-facing failure. Server error bodies, callback parameters and credentials are omitted.</summary>
public sealed class OAuthException : Exception
{
    public OAuthFailure Failure { get; }

    internal OAuthException(OAuthFailure failure) : base(failure switch
    {
        OAuthFailure.Configuration => "Check the OAuth client, resource, scopes and callback configuration.",
        OAuthFailure.UnsafeEndpoint => "The request or authorization URL is outside the configured trust boundary.",
        OAuthFailure.Discovery => "The resource or issuer metadata is missing, mismatched or unsupported.",
        OAuthFailure.Registration => "The authorization server did not register a public client.",
        OAuthFailure.Unsupported => "This server does not advertise the required public-client flow.",
        OAuthFailure.Denied => "Authorization was declined.",
        OAuthFailure.Expired => "The authorization attempt expired. Start a new sign-in.",
        OAuthFailure.Transport => "The authorization server could not be reached in time.",
        OAuthFailure.Changed => "The account or credential changed during authorization. Start again.",
        OAuthFailure.SignInRequired => "Sign in to this account before continuing.",
        OAuthFailure.Storage => "The credential store could not complete the operation.",
        _ => "The authorization response was invalid."
    }) => Failure = failure;
}
