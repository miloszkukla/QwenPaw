using QwenPaw.Core;

namespace QwenPaw.Hub;

public delegate Task<HubRuntime> HubLauncher(HubLaunch launch, CancellationToken cancellationToken);

public sealed record HubRuntime(Uri Endpoint, IAsyncDisposable Lifetime);

/// <summary>Private launch parameters for a single generation. Keep the token inside the trusted host.</summary>
public sealed class HubLaunch
{
    private readonly HubBudgets _budgets;

    internal HubLaunch(string userId, string profileId, string root, string apiToken, HubBudgets budgets,
        CancellationToken stopping)
    {
        UserId = userId;
        ProfileId = profileId;
        ProfileRoot = root;
        ApiToken = apiToken;
        Stopping = stopping;
        _budgets = budgets;
    }

    public string UserId { get; }
    public string ProfileId { get; }
    public string ProfileRoot { get; }
    public string ApiToken { get; }
    public CancellationToken Stopping { get; }

    public IAgentLoop Wrap(IAgentLoop inner, HubBudgetPolicy? policy = null) =>
        _budgets.Wrap(UserId, inner, policy, Stopping);
}

/// <summary>Public status omits filesystem paths, internal endpoints and bearer credentials.</summary>
public sealed record HubProfile(string UserId, string ProfileId, bool Disabled, string Status, int Leases);

/// <summary>Hold the lease until the upstream request and any response stream have both finished.</summary>
public sealed class HubProfileLease : IDisposable
{
    private Action? _release;

    internal HubProfileLease(Uri endpoint, string apiToken, CancellationToken stopping, Action release)
    {
        Endpoint = endpoint;
        ApiToken = apiToken;
        Stopping = stopping;
        _release = release;
    }

    public Uri Endpoint { get; }
    public string ApiToken { get; }
    public CancellationToken Stopping { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
