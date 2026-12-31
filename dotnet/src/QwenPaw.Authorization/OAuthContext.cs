using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Authorization;

internal sealed class OAuthContext
{
    internal static readonly OAuthServer Router = new(new("https://openrouter.ai"),
        new("https://openrouter.ai/api/v1/auth/keys"), new("https://openrouter.ai/auth"), SupportsS256: true);

    internal OAuthOptions Options { get; }
    internal OAuthKey Key => Options.Key;
    internal string Scope { get; }
    internal string Binding { get; }
    internal bool IsRouter => Key.Purpose == OAuthPurpose.OpenRouter;
    internal bool IsMcp => Key.Purpose == OAuthPurpose.Mcp;
    internal bool IncludeResource => IsMcp || Options.IncludeResource;
    internal OAuthServer? Configured => IsRouter ? Router : Options.Server;

    internal OAuthContext(OAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        if (Key == null || !Identifier(Key.AgentId) || !Identifier(Key.SourceId) || Key.SourceRevision < 0 ||
            !Enum.IsDefined(Key.Purpose) || options.ClientId != null && !Identifier(options.ClientId, 2048) ||
            options.TimeoutSeconds is < 1 or > 600 || options.CallbackPort is < 0 or > 65535 ||
            options.CallbackPath is not { Length: > 0 and <= 256 } path || path[0] != '/' ||
            path.Contains("//", StringComparison.Ordinal) || path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-')))
            throw new OAuthException(OAuthFailure.Configuration);
        Endpoint(Key.Resource);
        if (!IsMcp && (Key.SourceId.ToLowerInvariant() is "codex" or "openai-codex" or "chatgpt" ||
            Key.Resource.Host is "chatgpt.com" or "auth.openai.com"))
            throw new OAuthException(OAuthFailure.Unsupported);
        if (IsRouter && (Key.Resource.AbsoluteUri != "https://openrouter.ai/api/v1" || options.Server != null ||
            options.TrustedIssuer != null || options.ClientId != null || options.Scope != null))
            throw new OAuthException(OAuthFailure.Configuration);
        if (!IsMcp && !IsRouter && options.ClientId == null)
            throw new OAuthException(OAuthFailure.Configuration);
        if (options.TrustedIssuer != null)
            Endpoint(options.TrustedIssuer);
        if (Configured is { } server)
            Validate(server);
        Scope = NormalizeScope(options.Scope);
        Binding = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { key = Key.StableId, options.ClientId, Scope, options.TrustedIssuer, Configured, IncludeResource })));
    }

    private static bool Identifier(string? id, int limit = 256) => !string.IsNullOrWhiteSpace(id) &&
        id.Length <= limit && !id.Any(char.IsControl) && id == id.Trim();

    internal static string NormalizeScope(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        if (value.Length > 4096 || value.Any(c => c is < ' ' or > '~' or '"' or '\\'))
            throw new OAuthException(OAuthFailure.Configuration);
        return string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    internal static Uri Endpoint(string? value, bool query = false) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) ? Endpoint(uri, query)
            : throw new OAuthException(OAuthFailure.UnsafeEndpoint);

    internal static Uri Endpoint(Uri uri, bool query = false)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != "https" &&
            !(uri.Scheme == "http" && uri.IsLoopback && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || !query && uri.Query.Length > 0 ||
            uri.OriginalString.Length > 4096 || uri.OriginalString.Any(c => char.IsControl(c) || c == '\\' || char.IsWhiteSpace(c)) ||
            uri.AbsolutePath.StartsWith("//", StringComparison.Ordinal) || uri.AbsolutePath.Contains("%2F", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.Contains("%5C", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.Contains("%25", StringComparison.OrdinalIgnoreCase))
            throw new OAuthException(OAuthFailure.UnsafeEndpoint);
        return uri;
    }

    internal static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;

    internal static void RequireOrigin(Uri candidate, Uri expected, bool query = false)
    {
        if (!SameOrigin(Endpoint(candidate, query), expected))
            throw new OAuthException(OAuthFailure.UnsafeEndpoint);
    }

    internal void ValidateIssuer(Uri issuer)
    {
        Endpoint(issuer);
        Uri? pinned = Options.TrustedIssuer ?? Configured?.Issuer;
        if (pinned != null ? pinned.AbsoluteUri != issuer.AbsoluteUri : !SameOrigin(issuer, Key.Resource))
            throw new OAuthException(OAuthFailure.UnsafeEndpoint);
        if (issuer.Host == "auth.openai.com")
            throw new OAuthException(OAuthFailure.Unsupported);
    }

    internal void Validate(OAuthServer server)
    {
        ValidateIssuer(server.Issuer);
        RequireOrigin(server.TokenEndpoint, server.Issuer);
        foreach (var endpoint in new[] { server.AuthorizationEndpoint, server.DeviceAuthorizationEndpoint, server.RegistrationEndpoint })
            if (endpoint != null)
                RequireOrigin(endpoint, server.Issuer);
        if (server.VerificationOrigin != null)
            Endpoint(server.VerificationOrigin);
    }

    internal void CheckGrant(OAuthGrant grant)
    {
        if (grant.BindingId != Binding || Scope.Length != 0 && grant.Scope != Scope || Options.ClientId != null && grant.ClientId != Options.ClientId ||
            Configured != null && grant.TokenEndpoint.AbsoluteUri != Configured.TokenEndpoint.AbsoluteUri ||
            !IsRouter && !Identifier(grant.ClientId, 2048))
            throw new OAuthException(OAuthFailure.SignInRequired);
        ValidateIssuer(grant.Issuer);
        RequireOrigin(grant.TokenEndpoint, grant.Issuer);
        Secret(grant.AccessToken, bearer: true);
        if (grant.RefreshToken != null)
            Secret(grant.RefreshToken);
    }

    internal void CheckDestination(Uri destination)
    {
        var resource = Key.Resource;
        RequireOrigin(destination, resource, query: !IsMcp);
        string root = resource.AbsolutePath.TrimEnd('/');
        bool matches = IsMcp ? destination.AbsoluteUri == resource.AbsoluteUri :
            destination.AbsolutePath == resource.AbsolutePath || destination.AbsolutePath.StartsWith(root + "/", StringComparison.Ordinal);
        if (!matches)
            throw new OAuthException(OAuthFailure.UnsafeEndpoint);
    }

    internal static string Secret(string? value, bool bearer = false)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 16384 ||
            value.Any(c => c is < '!' or > '~' || bearer && !char.IsAsciiLetterOrDigit(c) && !"-._~+/=".Contains(c)))
            throw new OAuthException(OAuthFailure.Protocol);
        return value;
    }

    internal static string RandomValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    internal static string Challenge(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    internal static Uri Query(Uri endpoint, Dictionary<string, string> values) =>
        new(endpoint.AbsoluteUri + "?" + string.Join('&', values.Select(kv =>
            Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value))));
}
