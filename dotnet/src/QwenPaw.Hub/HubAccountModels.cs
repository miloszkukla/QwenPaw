namespace QwenPaw.Hub;

[Flags]
public enum HubScope
{
    Control = 1,
    Api = 2,
    All = Control | Api
}

public sealed record HubUser(string UserId, string Username, bool IsAdmin, bool Disabled);

public sealed record HubSession(string Token, HubUser User, HubScope Scope, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"HubSession({User.UserId}, {Scope}, {ExpiresAt:O})";
}

public sealed record HubInvitation(string InvitationId, string Code, DateTimeOffset ExpiresAt)
{
    public string BatchId { get; init; } = "";
    public override string ToString() => $"HubInvitation({InvitationId}, {ExpiresAt:O})";
}

public sealed record HubInvitationInfo(string InvitationId, DateTimeOffset ExpiresAt, bool Revoked, string? UsedBy)
{
    public string BatchId { get; init; } = "";
}

/// <summary>Bind the lifetime of an authenticated operation to Revoked and dispose after the operation.</summary>
public sealed class HubAccountLease : IDisposable
{
    private readonly CancellationTokenSource _source;
    private Action<HubAccountLease>? _release;

    internal HubAccountLease(HubUser user, HubScope scope, TimeSpan remaining, TimeProvider clock,
        Action<HubAccountLease> release)
    {
        User = user;
        Scope = scope;
        _source = new CancellationTokenSource(remaining, clock);
        Revoked = _source.Token;
        _release = release;
    }

    public HubUser User { get; }
    public HubScope Scope { get; }
    public CancellationToken Revoked { get; }

    internal void Revoke()
    {
        // A callback failure must not prevent cancellation of the user's other active requests.
        try { _source.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    public void Dispose()
    {
        var release = Interlocked.Exchange(ref _release, null);
        if (release == null)
            return;
        release(this);
        _source.Dispose();
    }
}
