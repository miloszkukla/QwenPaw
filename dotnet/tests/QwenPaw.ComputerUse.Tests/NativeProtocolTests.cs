using System.Text.Json;
using static QwenPaw.ComputerUse.Tests.NativeTestStream;

namespace QwenPaw.ComputerUse.Tests;

public sealed class NativeProtocolTests
{
    private static async Task CodeAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<ComputerUseException>(action);
        Assert.Equal(code, error.Code);
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task HelloIsRequiredAndCapabilityNeverTravelsWithAnOperation()
    {
        using var peer = new NativeTestStream();
        await CodeAsync("authentication_failed", () => peer.CallAsync("list_apps"));
        Assert.False(peer.HasWrite);
        await peer.HelloAsync();
        var hello = await peer.SentAsync();
        Assert.Equal("hello", Id(hello));
        Assert.Equal("hello", hello.GetProperty("method").GetString());
        Assert.Equal(2, hello.GetProperty("protocol_version").GetInt32());
        var args = hello.GetProperty("params");
        Assert.Equal(2, args.GetProperty("protocol_version").GetInt32());
        Assert.Equal(Capability, args.GetProperty("capability").GetString());
        var meta = hello.GetProperty("meta");
        Assert.Equal("", meta.GetProperty("session_id").GetString());
        Assert.Equal("", meta.GetProperty("turn_id").GetString());
        Assert.Equal(5000, meta.GetProperty("deadline_ms").GetInt32());
        await CodeAsync("duplicate_request", () => peer.Client.HelloAsync(Capability, peer.Guard));
        await CodeAsync("unsupported_operation", () => peer.CallAsync("launch_app"));
        await CodeAsync("unsupported_operation", () => peer.CallAsync("hello"));
        Assert.False(peer.HasWrite);

        var ids = new HashSet<string>();
        foreach (var method in new[] { "list_apps", "list_windows", "end_turn" })
        {
            var call = peer.CallAsync(method);
            var request = await peer.SentAsync();
            Assert.True(Guid.TryParseExact(Id(request), "N", out _));
            Assert.True(ids.Add(Id(request)));
            Assert.Equal(method, request.GetProperty("method").GetString());
            Assert.DoesNotContain(Capability, request.GetRawText());
            Assert.Equal(2, request.GetProperty("protocol_version").GetInt32());
            var scope = request.GetProperty("meta");
            Assert.Equal(Session, scope.GetProperty("session_id").GetString());
            Assert.Equal(Turn, scope.GetProperty("turn_id").GetString());
            Assert.Equal(Deadline, scope.GetProperty("deadline_ms").GetInt32());
            peer.Success(request);
            Assert.True((await call).GetProperty("changed").GetBoolean());
        }
        Assert.Equal(0, peer.Approvals);
    }

    [Theory]
    [InlineData("""{"request_id":"stale","ok":true,"result":{"protocol_version":2}}""", "invalid_frame")]
    [InlineData("""{"request_id":"hello","ok":"true","result":{"protocol_version":2}}""", "invalid_frame")]
    [InlineData("""{"request_id":"hello","ok":true,"result":{"protocol_version":"2"}}""", "protocol_mismatch")]
    [InlineData("""{"request_id":"hello","ok":true,"result":{"protocol_version":1}}""", "protocol_mismatch")]
    [InlineData("""{"request_id":"hello","ok":true,"ok":true,"result":{"protocol_version":2}}""", "invalid_frame")]
    [InlineData("""{"request_id":"hello","ok":false,"error":{"code":"authentication_failed"}}""", "authentication_failed")]
    public async Task MalformedOrUnauthenticatedHelloClosesStream(string message, string code)
    {
        using var peer = new NativeTestStream();
        peer.Json(System.Text.Encoding.UTF8.GetBytes(message));
        await CodeAsync(code, () => peer.Client.HelloAsync(Capability, peer.Guard));
        Assert.True(peer.Closed);
        await CodeAsync("runtime_disconnected", () => peer.CallAsync());
    }

    [Fact]
    public async Task CannotNegotiateApprovalBeforeAuthenticationCompletes()
    {
        using var peer = new NativeTestStream();
        peer.Challenge();
        await CodeAsync("invalid_frame", () => peer.Client.HelloAsync(Capability, peer.Guard));
        Assert.Equal("hello", Id(await peer.SentAsync()));
        Assert.False(peer.HasWrite);
        Assert.True(peer.Closed);
    }

    [Fact]
    public async Task InvalidUtf8InAnUnexaminedResultFieldIsRejected()
    {
        using var peer = new NativeTestStream();
        peer.Json([.. """{"request_id":"hello","ok":true,"result":{"protocol_version":2,"ignored":"""u8,
            34, 255, 34, 125, 125]);
        await CodeAsync("invalid_frame", () => peer.Client.HelloAsync(Capability, peer.Guard));
        Assert.True(peer.Closed);
    }

    [Fact]
    public async Task CancellationWhileWritingHeaderDoesNotStartPayload()
    {
        using var peer = new NativeTestStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Guard);
        await peer.ReadyAsync();
        int before = peer.WriteAttempts;
        var delay = new TaskCompletionSource();
        peer.DelayedHeader = delay;
        var call = peer.CallAsync(ct: stop.Token);
        Assert.Equal(before + 1, peer.WriteAttempts);
        await stop.CancelAsync();
        delay.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(peer.Guard));
        Assert.True(peer.Closed);
        Assert.Equal(before + 1, peer.WriteAttempts);
        Assert.False(peer.HasWrite);
    }

    [Fact]
    public async Task InvalidLengthsAndMalformedFramesAreNotReplayed()
    {
        foreach (byte[] bytes in new byte[][]
        {
            [0, 0, 0, 0], [1, 0, 0, 4], [255, 255, 255, 255], [1, 0, 0, 0, 255], [2, 0, 0, 0, 91, 93]
        })
        {
            using var peer = new NativeTestStream();
            await peer.ReadyAsync();
            peer.Push(bytes);
            await CodeAsync("invalid_frame", () => peer.CallAsync());
            await CodeAsync("runtime_disconnected", () => peer.CallAsync());
            Assert.True(peer.Closed);
            await peer.SentAsync();
            Assert.False(peer.HasWrite);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedReadAndAmbiguousWritesFailWithoutDiagnosticsOrRetry(bool failWrite)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        peer.FailFlush = failWrite;
        peer.Push([8, 0, 0, 0, 123]);
        peer.Eof();
        await CodeAsync("runtime_disconnected", () => peer.CallAsync());
        await CodeAsync("runtime_disconnected", () => peer.CallAsync());
        await peer.SentAsync();
        Assert.False(peer.HasWrite);
        Assert.True(peer.Closed);
    }

    [Theory]
    [InlineData("observe_window")]
    [InlineData("click")]
    [InlineData("close_window")]
    [InlineData("drag")]
    [InlineData("invoke_element")]
    [InlineData("press_key")]
    [InlineData("scroll")]
    [InlineData("sequence")]
    [InlineData("set_value")]
    [InlineData("type_text")]
    public async Task GuardedSuccessRequiresAnApproval(string method)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync(method);
        peer.Success(await peer.SentAsync());
        await CodeAsync("invalid_frame", () => call);
        Assert.True(peer.Closed);
    }

    [Theory]
    [InlineData(App, Location)]
    [InlineData(@"process:C:\Program Files\Example\Example.exe", @"C:\Program Files\Example\Example.exe")]
    public async Task OneMatchingChallengeUnblocksTheExactOperation(string app, string path)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        NativeApproval? observed = null;
        var parameters = JsonSerializer.SerializeToElement(new { observation_id = "observation-7", key = "a" });
        var call = peer.Client.RequestAsync("press_key", parameters, Deadline, (item, _) =>
        {
            observed = item;
            return ValueTask.FromResult(true);
        }, peer.Guard);
        var request = await peer.SentAsync();
        Assert.True(JsonElement.DeepEquals(parameters, request.GetProperty("params")));
        peer.Challenge(app: app, path: path);
        await peer.DecisionAsync("allow");
        peer.Success(request);
        Assert.True((await call).GetProperty("changed").GetBoolean());
        Assert.Equal(new NativeApproval("approval-1", app, "Example", path, "low", ""), observed);
        Assert.False(peer.HasWrite);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("turn")]
    [InlineData("deadline")]
    [InlineData("version")]
    [InlineData("app")]
    [InlineData("path")]
    [InlineData("relative")]
    [InlineData("display")]
    [InlineData("discovery")]
    public async Task ChallengeRejectsInvalidScopeOrIdentityBeforeHostApproval(string mismatch)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync(mismatch == "discovery" ? "list_apps" : "click");
        await peer.SentAsync();
        var path = mismatch switch
        {
            "relative" => "/Applications/../Other.app",
            "path" => "/Other.app",
            _ => Location
        };
        peer.Challenge(session: mismatch == "session" ? "other" : Session,
            turn: mismatch == "turn" ? "other" : Turn, deadline: mismatch == "deadline" ? 500 : Deadline,
            version: mismatch == "version" ? 1 : 2, display: mismatch == "display" ? "fake\nlabel" : "Example",
            app: mismatch switch { "app" => "other:" + path, "relative" => "app:" + path, _ => App }, path: path);
        await CodeAsync(mismatch == "version" ? "protocol_mismatch" : "invalid_frame", () => call);
        await peer.DecisionAsync("deny");
        Assert.Equal(0, peer.Approvals);
        Assert.True(peer.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DenialAndCallbackFailureNeverPermitHelperSuccess(bool callbackFails)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync(approval: (_, _) => callbackFails
            ? throw new InvalidOperationException("private approval diagnostic")
            : ValueTask.FromResult(false));
        var request = await peer.SentAsync();
        peer.Challenge();
        await peer.DecisionAsync("deny");
        peer.Success(request);
        await CodeAsync("invalid_frame", () => call);
        Assert.True(peer.Closed);
    }

    [Fact]
    public async Task NormalDenialAndEarlyNativeErrorsRemainUsableAndSanitized()
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var denied = peer.CallAsync(approval: (_, _) => ValueTask.FromResult(false));
        var request = await peer.SentAsync();
        peer.Challenge();
        await peer.DecisionAsync("deny");
        peer.Failure(request, "app_denied");
        await CodeAsync("app_denied", () => denied);

        foreach (var error in new[] { "desktop_busy", "stale_observation", "private native output" })
        {
            var call = peer.CallAsync();
            peer.Failure(await peer.SentAsync(), error);
            await CodeAsync(error.Contains(' ') ? "native_error" : error, () => call);
        }
        Assert.False(peer.HasWrite);
        Assert.False(peer.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsASecondDecisionOrCrossOperationReplay(bool newOperation)
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync();
        var request = await peer.SentAsync();
        peer.Challenge();
        await peer.DecisionAsync("allow");
        if (newOperation)
        {
            peer.Success(request);
            await call;
            call = peer.CallAsync();
            await peer.SentAsync();
        }
        var reverse = newOperation ? "approval-1" : "approval-2";
        peer.Challenge(reverse);
        await CodeAsync("invalid_frame", () => call);
        await peer.DecisionAsync("deny", reverse);
        Assert.Equal(1, peer.Approvals);
        Assert.True(peer.Closed);
    }

    [Fact]
    public async Task SingleFlightRejectsConcurrentCallsAndWrongResultId()
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync("list_apps");
        await peer.SentAsync();
        await CodeAsync("duplicate_request", () => peer.CallAsync("list_windows"));
        Assert.False(peer.HasWrite);
        peer.Reply(new { request_id = "unrelated", ok = true, result = new { } });
        await CodeAsync("invalid_frame", () => call);
        Assert.True(peer.Closed);
    }

    [Fact]
    public async Task SlowApprovalDoesNotConsumeTheMachineDeadline()
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = peer.CallAsync(approval: (_, _) =>
        {
            entered.SetResult();
            return new ValueTask<bool>(decision.Task);
        });
        var request = await peer.SentAsync();
        peer.Challenge();
        await entered.Task.WaitAsync(peer.Guard);
        peer.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(call.IsCompleted);
        decision.SetResult(true);
        await peer.DecisionAsync("allow");
        peer.Clock.Advance(TimeSpan.FromMilliseconds(Deadline - 1));
        peer.Success(request);
        await call;
        Assert.False(peer.Closed);
    }

    [Fact]
    public async Task ApprovalTimeoutDeniesAndIgnoresLateAllow()
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = peer.CallAsync(approval: (_, ct) =>
        {
            entered.SetResult(ct);
            return new ValueTask<bool>(decision.Task);
        });
        var request = await peer.SentAsync();
        peer.Challenge();
        var token = await entered.Task.WaitAsync(peer.Guard);
        peer.Clock.Advance(TimeSpan.FromMinutes(5));
        await peer.DecisionAsync("deny");
        Assert.True(token.IsCancellationRequested);
        decision.SetResult(true);
        peer.Failure(request, "app_denied");
        await CodeAsync("app_denied", () => call);
        Assert.False(peer.HasWrite);
    }

    [Fact]
    public async Task MachineTimeoutInterruptsBlockedReadWithoutReplaying()
    {
        using var peer = new NativeTestStream();
        await peer.ReadyAsync();
        var call = peer.CallAsync();
        await peer.SentAsync();
        peer.Clock.Advance(TimeSpan.FromMilliseconds(Deadline));
        await CodeAsync("request_timeout", () => call);
        Assert.True(peer.Closed);
        await CodeAsync("runtime_disconnected", () => peer.CallAsync());
        Assert.False(peer.HasWrite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationInterruptsReadOrPendingApproval(bool waitingForApproval)
    {
        using var peer = new NativeTestStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Guard);
        await peer.ReadyAsync();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = peer.CallAsync(approval: (_, _) =>
        {
            pending.SetResult();
            return new ValueTask<bool>(decision.Task);
        }, ct: stop.Token);
        await peer.SentAsync();
        if (waitingForApproval)
        {
            peer.Challenge();
            await pending.Task.WaitAsync(peer.Guard);
        }
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(peer.Guard));
        decision.SetResult(true);
        Assert.True(peer.Closed);
        Assert.False(peer.HasWrite);
    }
}
