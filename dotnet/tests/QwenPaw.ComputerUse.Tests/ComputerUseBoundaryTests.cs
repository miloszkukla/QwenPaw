using System.Text.Json;
using static QwenPaw.ComputerUse.Tests.DesktopScenario;

namespace QwenPaw.ComputerUse.Tests;

public sealed class ComputerUseBoundaryTests
{
    [Fact]
    public async Task StopDuringStartupCancelsAcquireAndDoesNotAllowAnotherTurnUntilDrained()
    {
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<IHelperLease> Start(CancellationToken ct)
        {
            starting.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                canceled.TrySetResult();
                await release.Task.WaitAsync(Token);
            }
            throw new InvalidOperationException();
        }

        await using var owner = new ComputerUseController("profile", Pin, _ => true,
            (_, _) => ValueTask.FromResult(AppDecision.Deny), null, Start, TimeSpan.Zero,
            new ActionBudget(TimeProvider.System));
        owner.SetEnabled(true);
        owner.SetAgentEnabled("agent", true);
        var turn = owner.BeginTurn(Scope, Token);
        var pending = turn.ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "list_windows" }), Token);
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        turn.Stop();
        try
        {
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
            Assert.True(turn.IsStopped);
            Assert.False(turn.Completion.IsCompleted);
            Assert.Equal("desktop_busy", Assert.Throws<ComputerUseException>(() =>
                owner.BeginTurn(Scope with { TurnId = "second" }, Token)).Code);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await turn.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
    }

    [Fact]
    public async Task ApprovalReturnedAfterLosingActiveChatIsDeniedAndCannotSaveAccess()
    {
        await using var f = new DesktopScenario
        {
            Pending = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        f.Begin();
        await f.DiscoverAsync();
        var action = f.Observe();
        var sent = await f.Wire.SentAsync();
        string id = f.Ask();
        await f.Waiting.Task.WaitAsync(f.Wire.Guard);
        f.Active = false;
        f.Pending.SetResult(AppDecision.AllowAlways);
        await f.Wire.DecisionAsync("deny", id);
        f.Wire.Failure(sent, "app_denied");
        await FailsAsync("app_denied", () => action);
        Assert.Empty(f.Owner.SavedApplications);
        await FailsAsync("turn_stopped", () => f.Observe());
    }

    [Fact]
    public async Task ImageCoordinatesConsumeCurrentSnapshotAndPartialSequenceClearsIt()
    {
        await using var f = new DesktopScenario { Choice = AppDecision.AllowOnce };
        f.Begin();
        await f.DiscoverAsync();
        var observing = f.Observe();
        var request = await f.Wire.SentAsync();
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(request, new
        {
            observation_id = "private-observation", window = Window(),
            screenshots = new[] { new { id = "screenshot-17", url = "data:image/png;base64,AQID" } }
        });
        var result = await observing;
        var image = Assert.Single(result.Images);
        Assert.DoesNotContain("screenshot-17", result.Text);
        Assert.DoesNotContain("base64", result.Text);
        Assert.Contains(image.Id, result.Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, image.Bytes.ToArray());
        var click = f.Execute(new { action = "click", screenshot_id = image.Id, x = 1, y = 2 });
        var press = await f.Wire.SentAsync();
        Assert.Equal("screenshot-17", press.GetProperty("params").GetProperty("screenshot_id").GetString());
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(press, Snapshot("refreshed"));
        Assert.True((await click).Success);
        var sequence = f.Execute(new
        {
            action = "sequence", steps = new[] { new { action = "type", text = "a" }, new { action = "type", text = "b" } }
        });
        var batch = await f.Wire.SentAsync();
        var parameters = batch.GetProperty("params");
        Assert.Equal("refreshed", parameters.GetProperty("observation_id").GetString());
        Assert.Equal("b", parameters.GetProperty("steps")[1].GetProperty("text").GetString());
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(batch, new { completed_steps = 1, error = new { code = "input_failed" } });
        var partial = await sequence;
        Assert.False(partial.Success);
        Assert.Contains("completed_steps", partial.Text);
        Assert.Equal(3, f.Decisions.Count);
        await FailsAsync("observation_required", () => f.Execute(new { action = "type", text = "b" }));
        Assert.False(f.Wire.HasWrite);
    }

    [Fact]
    public async Task WrongAppInObservationIsNeverReturnedAndRetiresConnection()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        await f.DiscoverAsync();
        var pending = f.Observe();
        var message = await f.Wire.SentAsync();
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(message, Snapshot(app: "app:/Applications/Other.app"));
        await FailsAsync("invalid_frame", () => pending);
        await f.Turn.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.True(f.Wire.Closed);
    }

    [Fact]
    public async Task HandoffExposesNoOtherWindowTitleAndRequiresFreshDiscovery()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        await f.DiscoverAsync();
        _ = await f.ObserveAsync();
        var pending = f.Execute(new { action = "close_window" });
        var message = await f.Wire.SentAsync();
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(message, new
        {
            dispatched = true, requires_observe = true, next_action = "observe_window",
            window = Window("app:/Applications/Other.app")
        });
        var publicResult = await pending;
        Assert.DoesNotContain("Other.app", publicResult.Text);
        Assert.DoesNotContain("private document", publicResult.Text);
        Assert.Contains("list_windows", publicResult.Text);
        await FailsAsync("window_not_found", () => f.Observe());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopRetainsDesktopUntilTheHostLaunchCallbackHasSettled(bool timeout)
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask Launch(AppApproval app, CancellationToken ct)
        {
            started.SetResult(ct);
            await release.Task.WaitAsync(Token);
        }

        await using var f = new DesktopScenario(handler: Launch,
            cleanupTimeout: timeout ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromSeconds(10));
        f.Begin();
        await f.DiscoverAsync(catalog: true);
        var action = f.Execute(new { action = "launch_app", app = App });
        var launchToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Task cleanup = f.Turn.StopAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => action);
            Assert.True(launchToken.IsCancellationRequested);
            Assert.True(f.Wire.Closed);
            if (timeout)
                await FailsAsync("launch_cleanup_unconfirmed", () => cleanup.WaitAsync(TimeSpan.FromSeconds(3), Token));
            else Assert.False(cleanup.IsCompleted);
            Assert.Equal(0, f.Disposals);
            var busy = Assert.Throws<ComputerUseException>(() =>
                f.Owner.BeginTurn(Scope with { TurnId = "second" }, Token));
            Assert.Equal(timeout ? "launch_cleanup_unconfirmed" : "desktop_busy", busy.Code);
        }
        finally { release.TrySetResult(); }

        await f.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal(1, f.Disposals);
        if (!timeout)
        {
            await cleanup;
            f.Begin(Scope with { TurnId = "third" });
            Assert.False(f.Turn.IsStopped);
        }
    }
}
