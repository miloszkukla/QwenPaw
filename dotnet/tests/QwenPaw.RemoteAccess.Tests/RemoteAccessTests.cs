using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class RemoteAccessTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ValueTask<RemoteChatResponse?> Deny(RemoteChatRequest request, CancellationToken ct) =>
        ValueTask.FromResult<RemoteChatResponse?>(null);

    [Fact]
    public async Task ConstructionIsOfflineAndPkceIsSingleUseOriginBoundAndExpiring()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        Assert.False(client.Status.Enrolled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(["default"], Deny, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateMobileLoginAsync(Token));
        foreach (var address in new[] { "https://elsewhere.test", "http://localhost", "http://127.0.0.1/path",
            "http://user@127.0.0.1", "http://127.0.0.1?a=1" })
            await Assert.ThrowsAsync<ArgumentException>(() => client.BeginEnrollmentAsync("name", new(address), Token));
        var (nonce, state) = await f.BeginAsync(client, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteEnrollmentAsync(nonce, "other", "code", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteEnrollmentAsync("wrong", state, "code", Token));
        f.Clock.Advance(600);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteEnrollmentAsync(nonce, state, "code", Token));
        (nonce, state) = await f.BeginAsync(client, Token);
        await client.CancelEnrollmentAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteEnrollmentAsync(nonce, state, "code", Token));
        Assert.Empty(f.Calls);
        (nonce, state) = await f.BeginAsync(client, Token);
        var status = await client.CompleteEnrollmentAsync(nonce, state, "code", Token);
        Assert.Equal(new RemoteAccessStatus(true, true, false, false, f.Node, f.Account, "local"), status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteEnrollmentAsync(nonce, state, "code", Token));
        Assert.Equal(3, f.Calls.Count);
        Assert.Equal(0, f.Connections);
        var encrypted = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(f.FilePath, Token));
        foreach (string secret in new[] { f.Credential, f.LoginToken, f.Refresh, f.Account, f.Enrollment })
        {
            Assert.DoesNotContain(secret, encrypted);
            if (secret != f.Account) Assert.DoesNotContain(secret, JsonSerializer.Serialize(status));
        }
    }

    [Fact]
    public async Task MobileRequestIsExplicitBoundShortLivedAndRequiresCurrentVerification()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        await f.EnrollAsync(client, Token);
        f.Clock.Advance(100);
        var link = await client.CreateMobileLoginAsync(Token);
        Assert.Contains("POST /api/cli/v1/oauth/refresh", f.Calls);
        Assert.Equal($"https://platform.example/m/?node_id={f.Node:D}#ticket={f.MobileTicket}", link.Url.AbsoluteUri);
        Assert.DoesNotContain(f.MobileTicket, link.ToString());
        Assert.DoesNotContain(f.MobileTicket, JsonSerializer.Serialize(link));
        Assert.DoesNotContain(f.MobileTicket, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(f.FilePath, Token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CreateMobileLoginAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetMobileStatusAsync(Guid.NewGuid(), Token));
        var claimed = await client.GetMobileStatusAsync(link.RequestId, Token);
        Assert.Equal("123456", claimed.VerificationCode);
        Assert.DoesNotContain("123456", JsonSerializer.Serialize(claimed));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ApproveMobileLoginAsync(link.RequestId, "000000", Token));
        Assert.Equal(0, f.Approvals);
        await client.ApproveMobileLoginAsync(link.RequestId, "123456", Token);
        f.PhoneStatus = "claimed"; // A stale status must never trigger a second approval.
        _ = await client.GetMobileStatusAsync(link.RequestId, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ApproveMobileLoginAsync(link.RequestId, "123456", Token));
        Assert.Equal(1, f.Approvals);
        Assert.True(await client.CancelMobileLoginAsync(link.RequestId, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetMobileStatusAsync(link.RequestId, Token));
        _ = await client.CreateMobileLoginAsync(Token);
        f.Clock.Advance(61);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetMobileStatusAsync(link.RequestId, Token));
    }

    [Fact]
    public async Task LogoutRetainsNodeButNewLoginCannotChangeAccount()
    {
        using var f = new SyntheticPlatform();
        await using (var client = f.Open())
        {
            await f.EnrollAsync(client, Token);
            Assert.True(await client.LogoutAsync(Token));
            Assert.True(client.Status.Enrolled);
            Assert.False(client.Status.SignedIn);
        }
        await using var restored = f.Open();
        f.Account = "account-B";
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.EnrollAsync(restored, Token));
        Assert.Equal("account-A", restored.Status.AccountId);
        Assert.False(restored.Status.SignedIn);
        f.Account = "account-A";
        var same = await f.EnrollAsync(restored, Token);
        Assert.True(same.Enrolled);
        Assert.Single(f.Calls, p => p == "POST " + RemotePlatform.Nodes);
    }

    [Fact]
    public async Task ChangedAccountOnRefreshInvalidatesSessionWithoutChangingNode()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        await f.EnrollAsync(client, Token);
        f.Clock.Advance(100);
        f.Account = "account-B";
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CreateMobileLoginAsync(Token));
        Assert.False(client.Status.SignedIn);
        Assert.True(client.Status.Enrolled);
        Assert.Equal("account-A", client.Status.AccountId);
        Assert.False(await client.RevokeAsync(Token));
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task CanceledRemoteCleanupStillDeletesLocalBinding()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        await f.EnrollAsync(client, Token);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.False(await client.RevokeAsync(stop.Token));
        Assert.False(File.Exists(f.FilePath));
        Assert.False(await client.RevokeAsync(Token));
        await using var next = f.Open();
        Assert.False(next.Status.Enrolled);
    }

    [Fact]
    public async Task ExistingRegistrationIsRecoveryOnlyAndRevocable()
    {
        using var f = new SyntheticPlatform { Existing = true };
        await using var client = f.Open();
        var result = await f.EnrollAsync(client, Token);
        Assert.True(result.RecoveryRequired);
        Assert.False(result.Enrolled);
        Assert.Equal(f.Node, result.NodeId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(["default"], Deny, Token));
        Assert.True(await client.RevokeAsync(Token));
        Assert.False(File.Exists(f.FilePath));
        Assert.Contains($"DELETE {RemotePlatform.Nodes}/{f.Node:D}", f.Calls);
    }

    [Fact]
    public async Task UncertainRegistrationDoesNotResendOrLeakSecrets()
    {
        using var f = new SyntheticPlatform { RejectRegistration = true };
        await using (var client = f.Open())
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => f.EnrollAsync(client, Token));
            Assert.DoesNotContain(f.Credential, error.ToString());
            Assert.True(client.Status.RecoveryRequired);
        }
        await using var next = f.Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.BindAsync(Token));
        Assert.Single(f.Calls, p => p == "POST " + RemotePlatform.Nodes);
        Assert.False(await next.RevokeAsync(Token));
    }

    [Fact]
    public async Task FailedSaveRetainsReceiptForLocalRetryOnly()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        byte[]? fence = null;
        f.BeforeRegister = () =>
        {
            fence = File.ReadAllBytes(f.FilePath);
            File.WriteAllBytes(f.FilePath, [1]);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => f.EnrollAsync(client, Token));
        Assert.True(client.Status.RecoveryRequired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(["default"], Deny, Token));
        await File.WriteAllBytesAsync(f.FilePath, fence!, Token);
        await client.RetrySaveAsync(Token);
        Assert.True(client.Status.Enrolled);
        Assert.Single(f.Calls, call => call == "POST " + RemotePlatform.Nodes);
    }

    [Fact]
    public async Task DoesNotFollowRedirectsOrReturnAnUntrustedResponseBody()
    {
        using var f = new SyntheticPlatform { Redirect = true };
        await using var client = f.Open();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => f.EnrollAsync(client, Token));
        Assert.Equal(HttpStatusCode.Found, error.StatusCode);
        Assert.DoesNotContain(f.LoginToken, error.ToString());
        Assert.Single(f.Calls);
        Assert.False(client.Status.SignedIn);
    }

    [Theory]
    [InlineData("ws://relay.example/node")]
    [InlineData("wss://evil.example/node")]
    [InlineData("wss://relay.example:444/node")]
    [InlineData("wss://user@relay.example/node")]
    [InlineData("wss://relay.example/node?token=unsafe")]
    public async Task PinsWebSocketOriginAndPersistsNonceBeforeAttemptingConnection(string endpoint)
    {
        using var f = new SyntheticPlatform { RelayEndpoint = endpoint };
        await using (var client = f.Open())
        {
            await f.EnrollAsync(client, Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => client.RunAsync(["default"], Deny, Token));
            Assert.Equal(0, f.Connections);
        }
        f.RelayEndpoint = "wss://relay.example/node";
        await using var next = f.Open();
        await using var peer = f.Peer = new RelayPeer();
        var run = next.RunAsync(["default"], Deny, Token);
        await peer.ExpectAsync("hello").WaitAsync(TimeSpan.FromSeconds(5), Token);
        peer.Abort();
        await run;
        Assert.Equal(2, f.TicketRequests);
        Assert.Equal(1, f.Connections);
    }

    [Fact]
    public async Task LostRotationReplyRequiresRecoveryAcrossRestart()
    {
        using var f = new SyntheticPlatform { BeforeTicket = _ => throw new HttpRequestException("offline") };
        await using (var client = f.Open())
        {
            await f.EnrollAsync(client, Token);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.RunAsync(["default"], Deny, Token));
        }
        await using var next = f.Open();
        Assert.True(next.Status.RecoveryRequired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.RunAsync(["default"], Deny, Token));
        Assert.Equal(1, f.TicketRequests);
        Assert.True(await next.RevokeAsync(Token));
    }

    [Fact]
    public async Task RevocationDuringTicketIssueStopsLocallyEvenWhenRemoteDeletionFails()
    {
        using var f = new SyntheticPlatform { UnconfirmedDelete = true };
        await using var client = f.Open();
        await f.EnrollAsync(client, Token);
        var issuing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.BeforeTicket = async ct =>
        {
            issuing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var running = client.RunAsync(["default"], Deny, Token);
        await issuing.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(await client.RevokeAsync(Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(File.Exists(f.FilePath));
        Assert.Equal(0, f.Connections);
        await using var next = f.Open();
        Assert.False(next.Status.Enrolled);
        Assert.False(next.Status.SignedIn);
    }

    [Fact]
    public async Task EnrolledRelayChecksAgentHostGrantAndRunLifetimeThenDrainsOnRevoke()
    {
        using var f = new SyntheticPlatform();
        await using var client = f.Open();
        await f.EnrollAsync(client, Token);
        await using var peer = f.Peer = new RelayPeer();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async ValueTask<RemoteChatResponse?> Callback(RemoteChatRequest request, CancellationToken ct)
        {
            calls++;
            Assert.Equal(("owner", f.Account, f.Node, "work"),
                (request.ProfileId, request.AccountId, request.NodeId, request.AgentId));
            if (request.Operation == RemoteChatOperation.ListChats) return null;
            if (request.ChatId == "owned") return RemoteChatResponse.Json(new { title = "permitted" });
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { drained.TrySetResult(); }
            return null;
        }

        await Assert.ThrowsAsync<ArgumentException>(() => client.RunAsync([], Callback, stop.Token));
        var run = client.RunAsync(["work"], Callback, stop.Token);
        await peer.ExpectAsync("hello").WaitAsync(stop.Token);
        Assert.True(client.Status.IsRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(["work"], Callback, stop.Token));
        Assert.Equal(1, f.TicketRequests);
        void Send(string stream, string path, string agent = "work")
        {
            peer.Open(stream);
            peer.Push("data", stream, JsonSerializer.SerializeToUtf8Bytes(new { method = "GET", path, agent_id = agent }));
            peer.Push("end", stream);
        }

        Send("agent", "/chats/owned", "Work");
        await peer.ErrorAsync("agent", "UNSUPPORTED_OPERATION").WaitAsync(stop.Token);
        Send("blocked", "/workspace/files");
        await peer.ErrorAsync("blocked", "UNSUPPORTED_OPERATION").WaitAsync(stop.Token);
        Assert.Equal(0, calls);
        Send("refused", "/chats");
        await peer.ErrorAsync("refused", "UNSUPPORTED_OPERATION").WaitAsync(stop.Token);
        Assert.Equal(1, calls);
        Send("ok", "/chats/owned");
        var meta = await peer.ExpectAsync("result_meta", "ok").WaitAsync(stop.Token);
        Assert.Equal(200, meta.Metadata.GetProperty("status").GetInt32());
        var result = await peer.ExpectAsync("data", "ok").WaitAsync(stop.Token);
        Assert.Equal("{\"title\":\"permitted\"}", Encoding.UTF8.GetString(result.Payload));
        await peer.ExpectAsync("end", "ok").WaitAsync(stop.Token);
        Send("cancel", "/chats/slow");
        await started.Task.WaitAsync(stop.Token);
        Assert.True(await client.RevokeAsync(stop.Token));
        Assert.True(drained.Task.IsCompletedSuccessfully);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(client.Status.IsRunning);
        Assert.False(client.Status.Enrolled);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.CreateMobileLoginAsync(stop.Token));
        Assert.False(File.Exists(f.FilePath));
    }
}
