using System.Net;
using static QwenPaw.Hub.Tests.HubHttpFixture;

namespace QwenPaw.Hub.Tests;

public sealed class HubHttpTests
{
    [Fact]
    public async Task AdminInvitesMemberAndControlsSessionsBudgetsAndRuntime()
    {
        await using var api = new HubHttpFixture();
        var login = await api.Call("POST", "/api/auth/login", body: new { username = "owner", password = Password });
        Assert.Equal(200, login.Response.StatusCode);
        string admin = Json(login).GetProperty("token").GetString()!;
        var ownerId = Json(login).GetProperty("user").GetProperty("user_id").GetString();
        var self = await api.Call("PATCH", $"/api/hub/admin/users/{ownerId}", admin, new { disabled = true });
        Assert.Equal(403, self.Response.StatusCode);
        var invites = Json(await api.Call("POST", "/api/hub/admin/invite-batches", admin, new { count = 2 }));
        var code = invites[0].GetProperty("code").GetString()!;
        var register = await api.Call("POST", "/api/auth/register", body: new
        {
            username = "member", password = Password, invite_code = code
        });
        Assert.Equal(201, register.Response.StatusCode);
        var id = Json(register).GetProperty("user_id").GetString();
        Assert.False(Json(register).GetProperty("is_admin").GetBoolean());
        var member = api.Hub.Accounts.Login("member", Password).Token;
        var list = await api.Call("GET", "/api/hub/admin/invite-batches", admin);
        Assert.DoesNotContain(code, Text(list));
        var batchId = invites[0].GetProperty("batch_id").GetString();
        Assert.Equal(204, (await api.Call("POST", $"/api/hub/admin/invite-batches/{batchId}/revoke", admin)).Response.StatusCode);
        Assert.Equal(403, (await api.Call("GET", "/api/hub/admin/users", member)).Response.StatusCode);
        Assert.Equal(403, (await api.Call("POST", $"/api/hub/admin/users/{id}/runtime/enable", member)).Response.StatusCode);
        Assert.Equal(204, (await api.Call("PUT", $"/api/hub/admin/budgets/{id}", admin, new { token_limit = 123 })).Response.StatusCode);
        var summary = Json(await api.Call("GET", "/api/hub/me/usage", member));
        Assert.Equal(123, summary.GetProperty("member").GetProperty("remaining").GetInt64());
        Assert.False(summary.TryGetProperty("organization", out _));
        var start = await api.Call("POST", "/api/hub/me/runtime/start", member);
        Assert.Equal("running", Json(start).GetProperty("status").GetString());
        Assert.DoesNotContain("127.0.0.1", Text(start));
        Assert.DoesNotContain("api_token", Text(start));
        var disable = await api.Call("PATCH", $"/api/hub/admin/users/{id}", admin, new { disabled = true });
        Assert.Equal(200, disable.Response.StatusCode);
        Assert.Equal("stopped", api.Hub.Profiles.Get(id!).Status);
        Assert.Equal(401, (await api.Call("GET", "/api/hub/me", member)).Response.StatusCode);
    }

    [Fact]
    public async Task SessionScopeAndLocalBoundaryAreEnforcedBeforeLaunch()
    {
        await using var api = new HubHttpFixture();
        var control = api.Hub.Accounts.Login("owner", Password, HubScope.Control).Token;
        var scoped = api.Hub.Accounts.Login("owner", Password, HubScope.Api).Token;
        Assert.Equal(403, (await api.Call("GET", "/api/chats", control)).Response.StatusCode);
        Assert.Equal(403, (await api.Call("GET", "/api/hub/admin/users", scoped)).Response.StatusCode);
        Assert.Equal(200, (await api.Call("GET", "/api/auth/verify", scoped)).Response.StatusCode);
        Assert.Equal(401, (await api.Call("GET", $"/api/chats?access_token={scoped}")).Response.StatusCode);
        Assert.Equal(401, (await api.Call("GET", "/api/chats", scoped,
            configure: ctx => ctx.Request.Headers.Authorization = new[] { "Bearer " + scoped, "Bearer other" })).Response.StatusCode);
        Assert.Equal(403, (await api.Call("GET", "/api/chats", scoped,
            configure: ctx => ctx.Request.Headers.Host = "outside.invalid:8000")).Response.StatusCode);
        Assert.Equal(403, (await api.Call("GET", "/api/chats", scoped,
            configure: ctx => ctx.Request.Headers.Origin = "https://outside.invalid")).Response.StatusCode);
        Assert.Equal(403, (await api.Call("GET", "/api/chats", scoped,
            configure: ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1"))).Response.StatusCode);
        Assert.Equal(404, (await api.Call("GET", "/api/hub/unknown", scoped)).Response.StatusCode);
        Assert.Equal(400, (await api.Call("GET", "/api/chats/../auth/login", scoped)).Response.StatusCode);
        Assert.Equal(413, (await api.Call("POST", "/api/console/chat", scoped,
            configure: ctx => ctx.Request.ContentLength = 30_000_000)).Response.StatusCode);
        Assert.Equal(204, (await api.Call("POST", "/api/auth/logout", scoped)).Response.StatusCode);
        Assert.Equal(401, (await api.Call("GET", "/api/auth/verify", scoped)).Response.StatusCode);
        Assert.Empty(api.Hub.Profiles.List());
    }

    [Fact]
    public async Task ControlDefaultsRejectRoleInjectionAndThrottleAnonymousPosts()
    {
        await using var api = new HubHttpFixture();
        var malformed = await api.Call("POST", "/api/auth/register", body: new
        {
            username = "unauthorized", password = Password, invite_code = "none", role = "admin"
        });
        Assert.Equal(400, malformed.Response.StatusCode);
        for (int i = 0; i < 29; i++)
            await api.Call("POST", "/api/auth/login", body: new { });
        var denied = await api.Call("POST", "/api/auth/login", body: new { username = "owner", password = Password });
        Assert.Equal(429, denied.Response.StatusCode);
        Assert.Equal("no-store", denied.Response.Headers.CacheControl);
        Assert.Single(api.Hub.Accounts.ListUsers());
    }

    [Fact]
    public void StorageRequiresOneOwnerAndRejectsLinkedControlDatabase()
    {
        var root = Directory.CreateTempSubdirectory("paw-hub-db-");
        try
        {
            using (var db = new HubDatabase(root.FullName))
                Assert.Throws<IOException>(() => new HubDatabase(root.FullName));
            using (var reopened = new HubDatabase(root.FullName))
                Assert.Equal(root.FullName, reopened.Root);
            if (!OperatingSystem.IsWindows())
            {
                string control = Path.Combine(root.FullName, "control.db");
                string target = control + ".old";
                File.Move(control, target);
                File.CreateSymbolicLink(control, target);
                Assert.Throws<IOException>(() => new HubDatabase(root.FullName));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ProfileIdentifiersGrantNoAccessToOtherAccounts()
    {
        await using var api = new HubHttpFixture();
        api.Hub.Accounts.CreateUser("alice", Password);
        var owner = api.Hub.Accounts.Login("owner", Password);
        var member = api.Hub.Accounts.Login("alice", Password);
        var id = api.Hub.Profiles.Get(owner.User.UserId).ProfileId;
        Assert.Equal(404, (await api.Call("GET", $"/api/hub/runtimes/{id}", member.Token)).Response.StatusCode);
        Assert.Equal(404, (await api.Call("POST", $"/api/hub/runtimes/{id}/start", member.Token)).Response.StatusCode);
        var mine = api.Hub.Profiles.Get(member.User.UserId);
        string path = $"/api/hub/runtimes/{mine.ProfileId}";
        Assert.Equal(200, (await api.Call("GET", path, member.Token)).Response.StatusCode);
        Assert.Equal(200, (await api.Call("POST", path + "/disable", owner.Token)).Response.StatusCode);
        Assert.Equal(404, (await api.Call("POST", path + "/enable", member.Token)).Response.StatusCode);
        Assert.Equal(403, (await api.Call("POST", path + "/start", member.Token)).Response.StatusCode);
        Assert.Equal(200, (await api.Call("POST", path + "/enable", owner.Token)).Response.StatusCode);
        Assert.Equal(200, (await api.Call("POST", path + "/start", member.Token)).Response.StatusCode);
    }

    private sealed class RetryStop : IAsyncDisposable
    {
        public int Attempts;
        public ValueTask DisposeAsync()
        {
            if (++Attempts == 1) throw new IOException("transient stop failure");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task FailedShutdownRetainsDatabaseUntilRuntimeStops()
    {
        var root = Directory.CreateTempSubdirectory("paw-hub-stop-");
        try
        {
            var runtime = new RetryStop();
            var hub = new PawHub(root.FullName, (_, _) =>
                Task.FromResult(new HubRuntime(new Uri("http://127.0.0.1:31000"), runtime)));
            var user = hub.Accounts.InitializeAdmin("owner", Password);
            await hub.Profiles.StartAsync(user.UserId, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<HubException>(() => hub.DisposeAsync().AsTask());
            Assert.Throws<IOException>(() => new HubDatabase(root.FullName));
            await hub.DisposeAsync();
            Assert.Equal(2, runtime.Attempts);
            using var next = new HubDatabase(root.FullName);
        }
        finally { root.Delete(recursive: true); }
    }
}
