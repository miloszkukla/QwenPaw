using System.Text.Json.Serialization;

namespace QwenPaw.Authorization;

/// <summary>Host-owned secrets. Explicitly protect the token values when persisting a grant.</summary>
public sealed record OAuthGrant(string BindingId, Uri Issuer, Uri TokenEndpoint, string ClientId,
    string Scope, DateTimeOffset? ExpiresAt, [property: JsonIgnore] string AccessToken,
    [property: JsonIgnore] string? RefreshToken = null)
{
    public override string ToString() => "OAuth credential (private)";
}

public sealed record TokenSnapshot(long Revision, OAuthGrant? Grant);

/// <summary>Revisions must advance on every successful write, including sign-out and removal of an absent grant.</summary>
public interface IOAuthTokenStore
{
    ValueTask<TokenSnapshot> ReadAsync(OAuthKey key, CancellationToken cancellationToken);
    ValueTask<bool> TryWriteAsync(OAuthKey key, long expectedRevision, OAuthGrant? grant,
        CancellationToken cancellationToken);
}

/// <summary>Instance-local storage for hosts that deliberately forget all credentials on exit.</summary>
public sealed class MemoryTokenStore : IOAuthTokenStore
{
    private readonly Dictionary<string, TokenSnapshot> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ValueTask<TokenSnapshot> ReadAsync(OAuthKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_entries.GetValueOrDefault(key.StableId) ?? new TokenSnapshot(0, null));
        }
    }

    public ValueTask<bool> TryWriteAsync(OAuthKey key, long expectedRevision, OAuthGrant? grant,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = key.StableId;
            long actual = _entries.GetValueOrDefault(id)?.Revision ?? 0;
            if (actual != expectedRevision)
                return ValueTask.FromResult(false);
            _entries[id] = new(checked(actual + 1), grant);
            return ValueTask.FromResult(true);
        }
    }
}
