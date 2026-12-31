using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Hub.Tests;

public sealed class HubAccountTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qw-hub-account-").FullName;
    private readonly TestClock _clock = new();
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));

    [Fact]
    public async Task ConcurrentInitializationCreatesOnlyOneAdministrator()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        var other = new HubAccounts(db);
        Assert.False(accounts.HasUsers());
        Assert.Equal("bootstrap_required", Assert.Throws<HubException>(() =>
            accounts.CreateUser("member", _password)).Code);
        var outcomes = await Race(() => accounts.InitializeAdmin("alpha", _password),
            () => other.InitializeAdmin("beta", _password));
        Assert.Contains("already_initialized", outcomes);
        Assert.Contains("ok", outcomes);
        Assert.True(accounts.HasUsers());
        Assert.True(Assert.Single(accounts.ListUsers()).IsAdmin);
    }

    [Fact]
    public async Task ConcurrentDemotionsPreserveAnEnabledAdminAndRollbackFailedChanges()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        var owner = accounts.InitializeAdmin("owner", _password);
        var admin = accounts.CreateUser("second", _password, true);
        var outcomes = await Race(() => accounts.UpdateUser(owner.UserId, disabled: true),
            () => accounts.UpdateUser(admin.UserId, isAdmin: false));
        Assert.Contains("last_admin", outcomes);
        Assert.Contains("ok", outcomes);
        var survivor = Assert.Single(accounts.ListUsers(), u => u.IsAdmin && !u.Disabled);
        Assert.Equal("last_admin", Assert.Throws<HubException>(() =>
            accounts.UpdateUser(survivor.UserId, disabled: true)).Code);
        Assert.Equal(survivor, accounts.GetUser(survivor.UserId));
    }

    [Fact]
    public void RestartPreservesSessionsAndInvitesWithoutStoringTheSecretValues()
    {
        HubSession session;
        HubInvitation invite;
        using (var db = new HubDatabase(_root, _clock))
        {
            var accounts = new HubAccounts(db);
            var user = accounts.InitializeAdmin("  Owner  ", _password);
            Assert.Equal("Owner", user.Username);
            accounts.CreateUser("member", _password);
            session = accounts.Login("owner", _password);
            invite = Assert.Single(accounts.CreateInvitations(1, TimeSpan.FromDays(4)));
            Assert.DoesNotContain(session.Token, session.ToString());
            Assert.DoesNotContain(invite.Code, invite.ToString());
            Assert.DoesNotContain(invite.Code, JsonSerializer.Serialize(accounts.ListInvitations()));

            using var connection = db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(DISTINCT password_salt) FROM hub_users";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(DISTINCT password_hash) FROM hub_users";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = "SELECT token_hash FROM hub_sessions";
            Assert.Equal(Digest(session.Token), command.ExecuteScalar());
            command.CommandText = "SELECT code_hash FROM hub_invitations";
            Assert.Equal(Digest(invite.Code), command.ExecuteScalar());
        }

        string contents = Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_root, "control.db")));
        Assert.DoesNotContain(_password, contents);
        Assert.DoesNotContain(session.Token, contents);
        Assert.DoesNotContain(invite.Code, contents);
        using var reopened = new HubDatabase(_root, _clock);
        var restored = new HubAccounts(reopened);
        using var lease = restored.Require(session.Token, HubScope.All);
        Assert.Equal(session.User, lease.User);
        Assert.False(restored.Register("newcomer", _password, invite.Code).IsAdmin);
    }

    [Fact]
    public void LogoutRevokesOnlyTheMatchingTokenAcrossAllItsLeases()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        var owner = accounts.InitializeAdmin("owner", _password);
        string first = accounts.Login("owner", _password).Token;
        string second = accounts.Login("owner", _password).Token;
        Assert.NotEqual(first, second);
        using var control = accounts.Require(first, HubScope.Control);
        using var api = accounts.Require(first, HubScope.Api);
        using var separate = accounts.Require(second, HubScope.All);
        accounts.Logout(first);
        Assert.True(control.Revoked.IsCancellationRequested);
        Assert.True(api.Revoked.IsCancellationRequested);
        Assert.False(separate.Revoked.IsCancellationRequested);
        Assert.Equal(401, Assert.Throws<HubException>(() => accounts.Require(first, HubScope.Api)).Status);
        accounts.RevokeSessions(owner.UserId);
        Assert.True(separate.Revoked.IsCancellationRequested);
        Assert.Equal(401, Assert.Throws<HubException>(() => accounts.Require(second, HubScope.Control)).Status);
    }

    [Theory]
    [InlineData(HubScope.Control, HubScope.Api)]
    [InlineData(HubScope.Api, HubScope.Control)]
    public void ScopeChecksAndExpiryApplyToBothExistingAndNewRequests(HubScope allowed, HubScope forbidden)
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        accounts.InitializeAdmin("owner", _password);
        var login = accounts.Login("owner", _password, allowed);
        using var lease = accounts.Require(login.Token, allowed);
        Assert.Equal(allowed, lease.Scope);
        Assert.Equal(403, Assert.Throws<HubException>(() => accounts.Require(login.Token, forbidden)).Status);
        Assert.Equal(403, Assert.Throws<HubException>(() => accounts.Require(login.Token, HubScope.All)).Status);
        Assert.Throws<HubException>(() => accounts.Require(login.Token, 0));
        Assert.Throws<HubException>(() => accounts.Login("owner", _password, (HubScope)8));
        Assert.Equal(_clock.GetUtcNow().AddDays(7), login.ExpiresAt);
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromTicks(1));
        Assert.False(lease.Revoked.IsCancellationRequested);
        _clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(lease.Revoked.IsCancellationRequested);
        Assert.Equal(401, Assert.Throws<HubException>(() => accounts.Require(login.Token, allowed)).Status);
    }

    [Fact]
    public void RoleChangeDisableAndResetCancelExistingLeases()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        accounts.InitializeAdmin("owner", _password);
        var member = accounts.CreateUser("member", _password);
        using var beforePromotion = accounts.Require(accounts.Login("member", _password).Token, HubScope.Control);
        accounts.UpdateUser(member.UserId, isAdmin: true);
        Assert.True(beforePromotion.Revoked.IsCancellationRequested);
        using var promoted = accounts.Require(accounts.Login("member", _password).Token, HubScope.All);
        Assert.True(promoted.User.IsAdmin);
        accounts.UpdateUser(member.UserId, disabled: true);
        Assert.True(promoted.Revoked.IsCancellationRequested);
        Assert.Equal("invalid_credentials", Assert.Throws<HubException>(() => accounts.Login("member", _password)).Code);
        accounts.UpdateUser(member.UserId, isAdmin: false, disabled: false);
        var session = accounts.Login("member", _password);
        using var beforeReset = accounts.Require(session.Token, HubScope.Api);
        string replacement = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        accounts.ResetPassword(member.UserId, replacement);
        Assert.True(beforeReset.Revoked.IsCancellationRequested);
        Assert.Throws<HubException>(() => accounts.Require(session.Token, HubScope.Api));
        Assert.Throws<HubException>(() => accounts.Login("member", _password));
        Assert.Equal(member, accounts.Login("member", replacement).User);
    }

    [Fact]
    public async Task OnlyOneConcurrentRedemptionCanCommitAndUsernameConflictsPreserveTheCode()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        accounts.InitializeAdmin("owner", _password);
        var invite = Assert.Single(accounts.CreateInvitations(1, TimeSpan.FromDays(1)));
        Assert.Equal("username_taken", Assert.Throws<HubException>(() =>
            accounts.Register("OWNER", _password, invite.Code)).Code);
        Assert.Null(Assert.Single(accounts.ListInvitations()).UsedBy);
        var outcomes = await Race(() => accounts.Register("alpha", _password, invite.Code),
            () => accounts.Register("beta", _password, invite.Code));
        Assert.Contains("ok", outcomes);
        Assert.Contains("invitation_used", outcomes);
        var member = Assert.Single(accounts.ListUsers(), u => !u.IsAdmin);
        Assert.Equal(member.UserId, Assert.Single(accounts.ListInvitations()).UsedBy);
    }

    [Fact]
    public void BatchRevocationPreservesRedeemedAccountsAndUnrelatedInvitations()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        accounts.InitializeAdmin("owner", _password);
        var first = accounts.CreateInvitations(3, TimeSpan.FromHours(2));
        var second = accounts.CreateInvitations(2, TimeSpan.FromHours(1));
        Assert.All(first, invite => Assert.Equal(first[0].BatchId, invite.BatchId));
        Assert.NotEqual(first[0].BatchId, second[0].BatchId);
        var user = accounts.Register("member", _password, first[0].Code);
        accounts.RevokeInvitationBatch(first[0].BatchId);
        Assert.Equal(user, accounts.GetUser(user.UserId));
        var used = Assert.Single(accounts.ListInvitations(), i => i.UsedBy != null);
        Assert.False(used.Revoked);
        Assert.Equal(user.UserId, used.UsedBy);
        foreach (var invite in first.Skip(1))
            Assert.Equal("invitation_revoked", Assert.Throws<HubException>(() =>
                accounts.Register("new", _password, invite.Code)).Code);
        accounts.RevokeInvitation(second[0].InvitationId);
        Assert.Equal("invitation_revoked", Assert.Throws<HubException>(() =>
            accounts.Register("new", _password, second[0].Code)).Code);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("invitation_expired", Assert.Throws<HubException>(() =>
            accounts.Register("new", _password, second[1].Code)).Code);
    }

    [Fact]
    public void BatchCreationRollsBackOnAnIntermediateFailure()
    {
        using var db = new HubDatabase(_root, _clock);
        var accounts = new HubAccounts(db);
        accounts.InitializeAdmin("owner", _password);
        Assert.Throws<HubException>(() => accounts.CreateInvitations(101, TimeSpan.FromDays(1)));
        Assert.Throws<HubException>(() => accounts.CreateInvitations(1, TimeSpan.Zero));
        using var connection = db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_second BEFORE INSERT ON hub_invitations
            WHEN (SELECT count(*) FROM hub_invitations) > 0
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;
            """;
        command.ExecuteNonQuery();
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => accounts.CreateInvitations(3, TimeSpan.FromHours(1)));
        Assert.Empty(accounts.ListInvitations());
    }

    private static string Digest(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static async Task<string[]> Race(Action first, Action second)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Run(Action action)
        {
            await gate.Task;
            try
            {
                action();
                return "ok";
            }
            catch (HubException ex)
            {
                return ex.Code;
            }
        }
        var tasks = new[] { Run(first), Run(second) };
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private readonly List<TestTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            _now += amount;
            foreach (var timer in _timers.ToArray())
                timer.FireIfDue();
        }

        private sealed class TestTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }

            public void FireIfDue()
            {
                if (_due <= clock._now)
                {
                    _due = null;
                    callback(state);
                }
            }

            public void Dispose() => clock._timers.Remove(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
