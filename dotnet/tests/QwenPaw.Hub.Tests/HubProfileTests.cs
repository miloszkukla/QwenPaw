using System.Text.Json;

namespace QwenPaw.Hub.Tests;

public sealed class HubProfileTests : IDisposable
{
    private sealed class Lifetime : IAsyncDisposable
    {
        public int Calls { get; private set; }
        public bool Fail { get; set; }
        public ValueTask DisposeAsync()
        {
            Calls++;
            if (Fail)
                throw new IOException("Disposal failed.");
            return ValueTask.CompletedTask;
        }
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-hub-profiles-");
    private readonly HubDatabase _db;
    private readonly HubAccounts _accounts;
    private readonly HubBudgets _budgets;
    private readonly string _first;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public HubProfileTests()
    {
        _db = new HubDatabase(_root.FullName);
        _accounts = new HubAccounts(_db);
        _budgets = new HubBudgets(_db);
        _first = _accounts.InitializeAdmin("../admin", Guid.NewGuid().ToString("N")).UserId;
    }

    private string AddUser() => _accounts.CreateUser("member", Guid.NewGuid().ToString("N")).UserId;

    private HubProfiles Open(HubLauncher launch, int capacity = 2) =>
        new(_db, _accounts, _budgets, launch, capacity);

    private static HubRuntime Runtime(int port = 14567, Lifetime? lifetime = null) =>
        new(new Uri($"http://127.0.0.1:{port}/"), lifetime ?? new Lifetime());

    [Fact]
    public async Task PrivateRootsAndIdentitySurviveReopenButCredentialsRotate()
    {
        string other = AddUser();
        var launches = new List<HubLaunch>();
        Task<HubRuntime> Launch(HubLaunch launch, CancellationToken _)
        {
            launches.Add(launch);
            return Task.FromResult(Runtime(15000 + launches.Count));
        }

        await using (var profiles = Open(Launch))
        {
            Assert.Equal("stopped", profiles.Get(_first).Status);
            Assert.Empty(launches);
            using var alice = await profiles.AcquireAsync(_first, Token);
            using var bob = await profiles.AcquireAsync(other, Token);
            Assert.NotEqual(alice.ApiToken, bob.ApiToken);
            Assert.NotEqual(launches[0].ProfileRoot, launches[1].ProfileRoot);
            Assert.Equal(launches[0].ApiToken, alice.ApiToken);
            Assert.Equal(Path.Combine(_root.FullName, "profiles", profiles.Get(_first).ProfileId),
                launches[0].ProfileRoot);
            Assert.DoesNotContain(alice.ApiToken, JsonSerializer.Serialize(profiles.List()));
            Assert.DoesNotContain(_root.FullName, JsonSerializer.Serialize(profiles.List()));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(launches[0].ProfileRoot));
        }
        await using var reopened = Open(Launch);
        Assert.Equal(2, reopened.List().Count);
        Assert.All(reopened.List(), p => Assert.Equal("stopped", p.Status));
        using var again = await reopened.AcquireAsync(_first, Token);
        Assert.Equal(launches[0].ProfileId, launches[2].ProfileId);
        Assert.Equal(launches[0].ProfileRoot, launches[2].ProfileRoot);
        Assert.NotEqual(launches[0].ApiToken, again.ApiToken);
        Assert.True(launches[0].Stopping.IsCancellationRequested);
    }

    [Fact]
    public async Task ConcurrentStartsShareOneLaunchAndStartingRuntimeCountsTowardCapacity()
    {
        var permission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string other = AddUser();
        int starts = 0;
        await using var profiles = Open(async (_, token) =>
        {
            Interlocked.Increment(ref starts);
            await permission.Task.WaitAsync(token);
            return Runtime();
        }, capacity: 1);

        var first = profiles.AcquireAsync(_first, Token);
        var second = profiles.AcquireAsync(_first, Token);
        try
        {
            Assert.Equal("starting", profiles.Get(_first).Status);
            var error = await Assert.ThrowsAsync<HubException>(() => profiles.StartAsync(other, Token));
            Assert.Equal("profile_capacity", error.Code);
            Assert.Equal(1, starts);
        }
        finally
        {
            permission.TrySetResult();
        }
        using var a = await first;
        using var b = await second;
        Assert.Equal(a.ApiToken, b.ApiToken);
        Assert.Equal(2, profiles.Get(_first).Leases);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task StopCancelsBeforeDrainIsIdempotentAndBlocksReadmission()
    {
        var lifetime = new Lifetime();
        await using var profiles = Open((_, _) => Task.FromResult(Runtime(lifetime: lifetime)));
        using var lease = await profiles.AcquireAsync(_first, Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stop = profiles.StopAsync(_first, caller.Token);
        var concurrent = profiles.StopAsync(_first, Token);
        await caller.CancelAsync();

        Assert.True(lease.Stopping.IsCancellationRequested);
        Assert.False(stop.IsCompleted);
        Assert.Equal("stopping", profiles.Get(_first).Status);
        Assert.Equal(0, lifetime.Calls);
        var denied = await Assert.ThrowsAsync<HubException>(() => profiles.AcquireAsync(_first, Token));
        Assert.Equal("profile_stopping", denied.Code);
        lease.Dispose();
        lease.Dispose();
        await Task.WhenAll(stop, concurrent).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(1, lifetime.Calls);
        Assert.Equal("stopped", profiles.Get(_first).Status);
        Assert.Equal(0, profiles.Get(_first).Leases);
    }

    [Fact]
    public async Task RestartWaitsForPriorGenerationAndRotatesBearer()
    {
        var lifetimes = new List<Lifetime>();
        await using var profiles = Open((_, _) =>
        {
            lifetimes.Add(new Lifetime());
            return Task.FromResult(Runtime(lifetime: lifetimes[^1]));
        });
        using var old = await profiles.AcquireAsync(_first, Token);
        var restart = profiles.RestartAsync(_first, Token);
        Assert.True(old.Stopping.IsCancellationRequested);
        Assert.Single(lifetimes);
        old.Dispose();
        Assert.Equal("running", (await restart).Status);
        Assert.Equal(1, lifetimes[0].Calls);
        using var current = await profiles.AcquireAsync(_first, Token);
        Assert.NotEqual(current.ApiToken, old.ApiToken);
        Assert.False(current.Stopping.IsCancellationRequested);
        Assert.Equal(2, lifetimes.Count);
    }

    [Fact]
    public async Task DisabledPolicySurvivesReopenAndCannotBeBypassedByRestart()
    {
        int launches = 0;
        Task<HubRuntime> Launch(HubLaunch _, CancellationToken __)
        {
            launches++;
            return Task.FromResult(Runtime());
        }
        await using (var profiles = Open(Launch))
        {
            await profiles.StartAsync(_first, Token);
            Assert.True((await profiles.DisableAsync(_first, Token)).Disabled);
        }

        await using var reopened = Open(Launch);
        Assert.Equal("disabled", reopened.Get(_first).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<HubException>(() => reopened.AcquireAsync(_first, Token))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<HubException>(() => reopened.RestartAsync(_first, Token))).Status);
        Assert.Equal(1, launches);
        Assert.Equal("stopped", (await reopened.EnableAsync(_first, Token)).Status);
        Assert.Equal(1, launches);
        Assert.Equal("running", (await reopened.StartAsync(_first, Token)).Status);
    }

    [Fact]
    public async Task AccountDisableBlocksReacquireAndStillAllowsStop()
    {
        string other = AddUser();
        var lifetime = new Lifetime();
        await using var profiles = Open((_, _) => Task.FromResult(Runtime(lifetime: lifetime)));
        await profiles.StartAsync(other, Token);
        _accounts.UpdateUser(other, disabled: true);
        Assert.Equal(403, (await Assert.ThrowsAsync<HubException>(() => profiles.AcquireAsync(other, Token))).Status);
        await profiles.StopAsync(other, Token);
        Assert.Equal(1, lifetime.Calls);
        await profiles.EnableAsync(other, Token);
        Assert.Equal(403, (await Assert.ThrowsAsync<HubException>(() => profiles.StartAsync(other, Token))).Status);
    }

    [Fact]
    public async Task DisableInterruptsStartupWithoutPublishingLateRuntime()
    {
        var lifetime = new Lifetime();
        await using var profiles = Open(async (_, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
            return Runtime(lifetime: lifetime);
        });

        var starting = profiles.StartAsync(_first, Token);
        var disabled = await profiles.DisableAsync(_first, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        Assert.Equal(1, lifetime.Calls);
        Assert.Equal("disabled", disabled.Status);
    }

    [Fact]
    public async Task InvalidOriginsAreDisposedBeforeCapacityCanBeReused()
    {
        string[] origins =
        [
            "http://localhost:14000", "http://127.1:14000", "http://127.0.0.2:14000/",
            "http://[::1]:14000", "http://127.0.0.1:0/", "http://127.0.0.1:14000/private",
            "http://127.0.0.1:14000/?x=y", "http://127.0.0.1:14000/#abc", "https://127.0.0.1:14000",
            "http://user@127.0.0.1:14000", "http://127.0.0.1:14000/../"
        ];
        var pending = new Queue<string>(origins);
        var lifetimes = new List<Lifetime>();
        await using var profiles = Open((_, _) =>
        {
            lifetimes.Add(new Lifetime());
            return Task.FromResult(new HubRuntime(new Uri(pending.Dequeue()), lifetimes[^1]));
        }, capacity: 1);
        foreach (var _ in origins)
        {
            var error = await Assert.ThrowsAsync<HubException>(() => profiles.AcquireAsync(_first, Token));
            Assert.Equal("invalid_runtime_endpoint", error.Code);
            Assert.Equal(1, lifetimes[^1].Calls);
        }
    }

    [Fact]
    public async Task DuplicateEndpointCannotCrossProfilesOrTerminateTheOriginalLifetime()
    {
        string other = AddUser();
        var original = new Lifetime();
        var duplicate = new Lifetime();
        await using var profiles = Open((l, _) =>
            Task.FromResult(Runtime(lifetime: l.UserId == _first ? original : duplicate)));
        using var first = await profiles.AcquireAsync(_first, Token);
        var denied = await Assert.ThrowsAsync<HubException>(() => profiles.AcquireAsync(other, Token));
        Assert.Equal("runtime_endpoint_in_use", denied.Code);
        Assert.Equal(1, duplicate.Calls);
        Assert.Equal(0, original.Calls);
        Assert.False(first.Stopping.IsCancellationRequested);
    }

    [Fact]
    public async Task FailedStopRetainsCapacityUntilRetried()
    {
        string other = AddUser();
        var lifetime = new Lifetime { Fail = true };
        await using var profiles = Open((l, _) =>
            Task.FromResult(Runtime(lifetime: l.UserId == _first ? lifetime : new Lifetime())), capacity: 1);
        await profiles.StartAsync(_first, Token);
        await Assert.ThrowsAsync<HubException>(() => profiles.StopAsync(_first, Token));
        lifetime.Fail = false;
        Assert.Equal("failed", profiles.Get(_first).Status);
        Assert.Equal("profile_capacity", (await Assert.ThrowsAsync<HubException>(() =>
            profiles.StartAsync(other, Token))).Code);
        await profiles.StopAsync(_first, Token);
        Assert.Equal("running", (await profiles.StartAsync(other, Token)).Status);
    }

    [Fact]
    public async Task ShutdownSignalsAllGenerationsAndAwaitsAllLeases()
    {
        string other = AddUser();
        await using var profiles = Open((l, _) => Task.FromResult(Runtime(l.UserId == _first ? 14001 : 14002)));
        using var one = await profiles.AcquireAsync(_first, Token);
        using var two = await profiles.AcquireAsync(other, Token);
        var stopping = profiles.DisposeAsync().AsTask();
        Assert.True(one.Stopping.IsCancellationRequested);
        Assert.True(two.Stopping.IsCancellationRequested);
        Assert.False(stopping.IsCompleted);
        one.Dispose();
        Assert.False(stopping.IsCompleted);
        two.Dispose();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal("hub_stopping", (await Assert.ThrowsAsync<HubException>(() =>
            profiles.AcquireAsync(_first, Token))).Code);
    }

    [Fact]
    public async Task LinkedDirectoryCannotRedirectLaunch()
    {
        if (OperatingSystem.IsWindows())
            return;
        int launches = 0;
        await using var profiles = Open((_, _) =>
        {
            launches++;
            return Task.FromResult(Runtime());
        });
        string path = Path.Combine(_root.FullName, "profiles", profiles.Get(_first).ProfileId);
        Directory.CreateSymbolicLink(path, _root.FullName);
        var error = await Assert.ThrowsAsync<HubException>(() => profiles.StartAsync(_first, Token));
        Assert.Equal("unsafe_profile_directory", error.Code);
        Assert.Equal(0, launches);
    }

    public void Dispose()
    {
        _db.Dispose();
        _root.Delete(recursive: true);
    }
}
