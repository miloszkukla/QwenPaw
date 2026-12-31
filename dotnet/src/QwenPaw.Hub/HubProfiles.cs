using System.Security.Cryptography;

namespace QwenPaw.Hub;

/// <summary>One Hub manages one set of private, on-demand runtime generations.</summary>
public sealed class HubProfiles : IAsyncDisposable
{
    private sealed class Slot(HubProfile info)
    {
        public HubProfile Info = info;
        public readonly SemaphoreSlim Lifecycle = new(1, 1);
        public Generation? Current;
    }

    private sealed class Generation
    {
        public readonly string ApiToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        public readonly CancellationTokenSource Stopping = new();
        public readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Cancellation;
        public HubRuntime? Runtime;
    }

    private enum ActionKind { Stop, Restart, Disable, Enable }

    private readonly Lock _gate = new();
    private readonly HubAccounts _accounts;
    private readonly HubBudgets _budgets;
    private readonly HubLauncher _launch;
    private readonly int _capacity;
    private readonly HubProfileStore _store;
    private readonly Dictionary<string, Slot> _slots;
    private TaskCompletionSource? _shutdown;

    public HubProfiles(HubDatabase db, HubAccounts accounts, HubBudgets budgets, HubLauncher launch, int capacity)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(budgets);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _accounts = accounts;
        _budgets = budgets;
        _launch = launch;
        _capacity = capacity;
        _store = new HubProfileStore(db);
        try
        {
            _slots = _store.Load().ToDictionary(p => p.UserId, p => new Slot(p), StringComparer.Ordinal);
        }
        catch
        {
            _store.Dispose();
            throw;
        }
    }

    private void CheckOpen()
    {
        if (_shutdown != null)
            throw new HubException(503, "hub_stopping");
    }

    private Slot Resolve(string userId)
    {
        lock (_gate)
        {
            CheckOpen();
            if (!_slots.TryGetValue(userId, out var slot))
            {
                var user = _accounts.GetUser(userId);
                if (user.UserId != userId)
                    throw new HubException(404, "unknown_user");
                slot = new Slot(_store.Create(userId));
                _slots.Add(userId, slot);
            }
            return slot;
        }
    }

    public HubProfile Get(string userId)
    {
        lock (_gate)
            return Resolve(userId).Info;
    }

    public IReadOnlyList<HubProfile> List()
    {
        lock (_gate)
        {
            CheckOpen();
            return _slots.Values.Select(s => s.Info).OrderBy(p => p.UserId, StringComparer.Ordinal).ToArray();
        }
    }

    public async Task<HubProfileLease> AcquireAsync(string userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var slot = Resolve(userId);
        lock (_gate)
        {
            if (slot.Info.Disabled)
                throw new HubException(403, "profile_disabled");
            if (slot.Current?.Cancellation != null)
                throw new HubException(409, "profile_stopping");
        }
        await slot.Lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StartLockedAsync(slot, cancellationToken);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckOpen();
                var current = slot.Current!;
                if (current.Cancellation != null)
                    throw new HubException(409, "profile_stopping");
                slot.Info = slot.Info with { Leases = slot.Info.Leases + 1 };
                return new HubProfileLease(current.Runtime!.Endpoint, current.ApiToken, current.Stopping.Token,
                    () => Release(slot, current));
            }
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    private void Release(Slot slot, Generation generation)
    {
        lock (_gate)
        {
            slot.Info = slot.Info with { Leases = slot.Info.Leases - 1 };
            if (generation.Cancellation != null && slot.Info.Leases == 0)
                generation.Drained.TrySetResult();
        }
    }

    public async Task<HubProfile> StartAsync(string userId, CancellationToken cancellationToken = default)
    {
        var lease = await AcquireAsync(userId, cancellationToken);
        lease.Dispose();
        return Get(userId);
    }

    public Task<HubProfile> StopAsync(string userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ActionKind.Stop, cancellationToken);

    public Task<HubProfile> RestartAsync(string userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ActionKind.Restart, cancellationToken);

    public Task<HubProfile> DisableAsync(string userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ActionKind.Disable, cancellationToken);

    public Task<HubProfile> EnableAsync(string userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ActionKind.Enable, cancellationToken);

    private async Task<HubProfile> ChangeAsync(string userId, ActionKind action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var slot = Resolve(userId);
        // Interrupt an in-flight launcher even when it still holds the lifecycle lock.
        // Once a stop is signalled the hub must finish draining even if its caller disconnects.
        lock (_gate)
        {
            CheckOpen();
            if (action != ActionKind.Enable)
                SignalStop(slot);
        }

        await slot.Lifecycle.WaitAsync();
        try
        {
            lock (_gate)
            {
                CheckOpen();
                if (action is ActionKind.Disable or ActionKind.Enable)
                {
                    bool disabled = action == ActionKind.Disable;
                    _store.SetDisabled(slot.Info, disabled);
                    slot.Info = slot.Info with { Disabled = disabled };
                    if (slot.Current == null)
                        slot.Info = slot.Info with { Status = disabled ? "disabled" : "stopped" };
                }
            }
            if (action != ActionKind.Enable)
                await StopLockedAsync(slot);
            if (action == ActionKind.Restart)
                await StartLockedAsync(slot, cancellationToken);
            lock (_gate)
                return slot.Info;
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    private void CheckAllowed(Slot slot)
    {
        CheckOpen();
        if (slot.Info.Disabled || _accounts.GetUser(slot.Info.UserId).Disabled)
            throw new HubException(403, "profile_disabled");
        if (slot.Current?.Cancellation != null)
            throw new HubException(409, "profile_stopping");
    }

    // Only the per-user lifecycle lock spans launches and disposal. Admission,
    // port ownership and lease counts are atomic across profiles under _gate.
    private async Task StartLockedAsync(Slot slot, CancellationToken cancellationToken)
    {
        Generation generation;
        HubProfile profile;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckAllowed(slot);
            profile = slot.Info;
            if (slot.Current != null)
            {
                _store.Root(profile.ProfileId, create: false);
                return;
            }
            if (_slots.Values.Count(s => s.Current != null) >= _capacity)
                throw new HubException(503, "profile_capacity");
            slot.Current = generation = new Generation();
            slot.Info = profile with { Status = "starting" };
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, generation.Stopping.Token);
            var root = _store.Root(profile.ProfileId, create: true);
            var launch = new HubLaunch(profile.UserId, profile.ProfileId, root, generation.ApiToken,
                _budgets, generation.Stopping.Token);
            linked.Token.ThrowIfCancellationRequested();
            var runtime = await _launch(launch, linked.Token);
            lock (_gate)
            {
                if (runtime?.Lifetime == null || _slots.Values.Any(s =>
                    ReferenceEquals(s.Current?.Runtime?.Lifetime, runtime.Lifetime)))
                    throw new HubException(503, "invalid_runtime");
                generation.Runtime = runtime;
                ValidateEndpoint(runtime.Endpoint);
                if (_slots.Values.Any(s => s != slot && s.Current?.Runtime?.Endpoint.Port == runtime.Endpoint.Port))
                    throw new HubException(503, "runtime_endpoint_in_use");
                linked.Token.ThrowIfCancellationRequested();
                CheckAllowed(slot);
                _store.Root(profile.ProfileId, create: false);
                slot.Info = slot.Info with { Status = "running" };
            }
        }
        catch (Exception error)
        {
            await StopLockedAsync(slot);
            if (error is OperationCanceledException)
                throw;
            lock (_gate)
                slot.Info = slot.Info with { Status = "failed" };
            if (error is HubException)
                throw;
            throw new HubException(503, "profile_launch_failed");
        }
    }

    private static void ValidateEndpoint(Uri? endpoint)
    {
        if (endpoint != null && endpoint.IsAbsoluteUri && endpoint.Port > 0)
        {
            string origin = $"http://127.0.0.1:{endpoint.Port}";
            if (endpoint.OriginalString == origin || endpoint.OriginalString == origin + "/")
                return;
        }
        throw new HubException(503, "invalid_runtime_endpoint");
    }

    private static void SignalStop(Slot slot)
    {
        if (slot.Current is not { } current)
            return;
        slot.Info = slot.Info with { Status = "stopping" };
        current.Cancellation ??= current.Stopping.CancelAsync();
        if (slot.Info.Leases == 0)
            current.Drained.TrySetResult();
    }

    private async Task StopLockedAsync(Slot slot)
    {
        Generation current;
        lock (_gate)
        {
            if (slot.Current == null)
                return;
            current = slot.Current;
            SignalStop(slot);
        }

        try { await current.Cancellation!; }
        catch (AggregateException) { /* A faulty callback must not bypass cleanup. */ }
        await current.Drained.Task;
        try
        {
            if (current.Runtime != null)
                await current.Runtime.Lifetime.DisposeAsync();
        }
        catch (Exception)
        {
            // Reserve capacity and endpoint ownership until a subsequent stop succeeds.
            lock (_gate)
                slot.Info = slot.Info with { Status = "failed" };
            throw new HubException(503, "profile_stop_failed");
        }

        lock (_gate)
        {
            current.Stopping.Dispose();
            slot.Current = null;
            slot.Info = slot.Info with { Status = slot.Info.Disabled ? "disabled" : "stopped" };
        }
    }

    public ValueTask DisposeAsync()
    {
        Slot[] slots;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_shutdown != null && !_shutdown.Task.IsFaulted)
                return new ValueTask(_shutdown.Task);
            _shutdown = completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            slots = [.. _slots.Values];
            foreach (var slot in slots)
                SignalStop(slot);
        }
        _ = ShutdownAsync(slots, completion);
        return new ValueTask(completion.Task);
    }

    private async Task ShutdownAsync(Slot[] slots, TaskCompletionSource completion)
    {
        try
        {
            await Task.WhenAll(slots.Select(DrainAsync));
            _store.Dispose();
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }

        async Task DrainAsync(Slot slot)
        {
            await slot.Lifecycle.WaitAsync();
            try { await StopLockedAsync(slot); }
            finally { slot.Lifecycle.Release(); }
        }
    }
}
