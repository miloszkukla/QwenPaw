using System.Text.Json;
using static QwenPaw.ComputerUse.Tests.DesktopScenario;

namespace QwenPaw.ComputerUse.Tests;

public sealed class ComputerUseTurnTests
{
    [Fact]
    public async Task DisabledRemoteAndInactiveChatsNeverAcquireAHelper()
    {
        await using var f = new DesktopScenario(enable: false);
        void Refused(DesktopChat chat, string code = "local_chat_required")
        {
            var ex = Assert.Throws<ComputerUseException>(() => f.Owner.BeginTurn(chat, Token));
            Assert.Equal(code, ex.Code);
        }

        Refused(Scope, "feature_disabled");
        f.Owner.SetEnabled(true);
        Refused(Scope, "feature_disabled");
        f.Owner.SetAgentEnabled("agent", true);
        Refused(Scope with { IsLocalDesktop = false });
        Refused(Scope with { OwnerInitiated = false });
        Refused(Scope with { ProfileId = "other" });
        Refused(Scope with { AgentId = "Agent" }, "feature_disabled");
        Refused(Scope with { SessionId = "" });
        Refused(Scope with { TurnId = "invalid\n" });
        Assert.Throws<ComputerUseException>(() => f.Owner.BeginTurn(Scope, CancellationToken.None));
        f.Active = false;
        Refused(Scope);
        f.Active = true;
        f.Begin();
        Refused(Scope with { TurnId = "next" }, "desktop_busy");
        await FailsAsync("observation_required", () => f.Execute(new { action = "type", text = "sample" }));
        await FailsAsync("window_not_found", () => f.Observe());
        f.Active = false;
        await FailsAsync("turn_stopped", () => f.Execute(new { action = "list_apps" }));
        await f.Turn.Completion;
        Assert.False(f.Owner.HasActiveTurn);
        Assert.Equal(0, f.Starts);
    }

    [Fact]
    public async Task OnlyCurrentElementReferencesAndThePrivateObservationReachTheHelper()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        await f.DiscoverAsync();
        string first = await f.ObserveAsync();
        var action = f.Execute(new { action = "invoke", element_id = first });
        var request = await f.Wire.SentAsync();
        Assert.Equal("invoke_element", request.GetProperty("method").GetString());
        var args = request.GetProperty("params");
        Assert.Equal("ax-0", args.GetProperty("element_id").GetString());
        Assert.Equal("private-observation", args.GetProperty("observation_id").GetString());
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Reply(request, Snapshot("private-next"));
        string next = Element(await action);
        Assert.NotEqual(first, next);
        Assert.Single(f.Decisions);
        await FailsAsync("stale_element", () => f.Execute(new { action = "invoke", element_id = first }));
        await FailsAsync("observation_required", () => f.Execute(new { action = "invoke", element_id = next }));
        Assert.False(f.Wire.HasWrite);
        var end = f.Turn.DisposeAsync();
        var ending = await f.Wire.SentAsync();
        Assert.Equal("end_turn", ending.GetProperty("method").GetString());
        f.Reply(ending, new { });
        await end;
        Assert.True(f.Wire.Closed);
        Assert.Equal(1, f.Disposals);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NoGrantForChangedIdentityDeniedOrFailedPrompt(bool swapped, bool faulted)
    {
        await using var f = new DesktopScenario { Choice = AppDecision.Deny, FailApproval = faulted };
        f.Begin();
        await f.DiscoverAsync();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var pending = f.Observe();
            var sent = await f.Wire.SentAsync();
            string challenge = f.Ask(swapped ? "app:/Applications/Other.app" : App);
            await f.Wire.DecisionAsync("deny", challenge);
            f.Wire.Failure(sent, "app_denied");
            await FailsAsync("app_denied", () => pending);
        }
        Assert.Equal(swapped ? 0 : faulted ? 2 : 1, f.Decisions.Count);
        Assert.Empty(f.Owner.SavedApplications);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("agent")]
    [InlineData("global")]
    [InlineData("session")]
    [InlineData("revoke")]
    [InlineData("chat")]
    [InlineData("dispose")]
    public async Task StopInterruptsPendingApprovalAndQueuedCallsAndRejectsLateAllow(string reason)
    {
        await using var f = new DesktopScenario
        {
            Pending = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        f.Begin();
        await f.DiscoverAsync();
        var pending = f.Observe();
        _ = await f.Wire.SentAsync();
        f.Ask();
        await f.Waiting.Task.WaitAsync(f.Wire.Guard);
        var queued = f.Execute(new { action = "list_windows" });
        switch (reason)
        {
            case "global": f.Owner.SetEnabled(false); break;
            case "agent": f.Owner.SetAgentEnabled("agent", false); break;
            case "revoke": f.Owner.RevokeApplication(App); break;
            case "session": f.Owner.EndSession("agent", Scope.SessionId); break;
            case "chat": f.ChatLifetime.Cancel(); break;
            case "dispose": await f.Turn.DisposeAsync(); break;
            default: await f.Owner.StopAsync(); break;
        }
        await f.Turn.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        f.Pending.SetResult(AppDecision.AllowAlways);
        Assert.Empty(f.Owner.SavedApplications);
        Assert.False(f.Wire.HasWrite);
        Assert.True(f.Wire.Closed);
        Assert.Equal(1, f.Starts);
        Assert.Equal(1, f.Disposals);
        await FailsAsync("turn_stopped", () => f.Observe());
    }

    [Fact]
    public async Task AmbiguousMutationDisconnectStopsTurnAndNeverReplays()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        await f.DiscoverAsync();
        _ = await f.ObserveAsync();
        var op = f.Execute(new { action = "type", text = "fixture" });
        var request = await f.Wire.SentAsync();
        Assert.Equal("type_text", request.GetProperty("method").GetString());
        await f.Wire.DecisionAsync("allow", f.Ask());
        f.Wire.Eof();
        await FailsAsync("runtime_disconnected", () => op);
        await f.Turn.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal(1, f.Starts);
        Assert.False(f.Wire.HasWrite);
        var error = Assert.Throws<ComputerUseException>(() => f.Owner.BeginTurn(Scope, Token));
        Assert.Equal("turn_stopped", error.Code);
    }

    [Fact]
    public async Task FailedHelperShutdownBlocksFutureTurns()
    {
        await using var f = new DesktopScenario { FailExit = true };
        f.Begin();
        await f.DiscoverAsync();
        await FailsAsync("helper_exit_unconfirmed", () => f.Turn.StopAsync());
        await FailsAsync("helper_exit_unconfirmed", () => f.Owner.StopAsync());
        var rejected = Assert.Throws<ComputerUseException>(() =>
            f.Owner.BeginTurn(Scope with { TurnId = "different" }, Token));
        Assert.Equal("helper_exit_unconfirmed", rejected.Code);
        Assert.Equal(1, f.Starts);
    }

    [Fact]
    public async Task ProcessBudgetChargesStepsAndNeverBlocksStop()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        f.Budget.Charge(59);
        await FailsAsync("rate_limited", () => f.Execute(new
        {
            action = "sequence", steps = new[] { new { action = "type", text = "a" }, new { action = "type", text = "b" } }
        }));
        var wait = await f.Execute(new { action = "wait", wait_ms = 0 });
        Assert.True(wait.Success);
        await FailsAsync("rate_limited", () => f.Execute(new { action = "list_apps" }));
        var stop = await f.Execute(new { action = "stop" });
        Assert.True(stop.Success);
        Assert.True(f.Turn.IsStopped);
        Assert.Equal(0, f.Starts);
    }

    [Fact]
    public async Task SessionGrantExpiresWithSessionAndSavedGrantCannotCrossProfilesAgentsOrPins()
    {
        await using var f = new DesktopScenario();
        f.Begin();
        await f.DiscoverAsync();
        _ = await f.ObserveAsync();
        await f.Turn.StopAsync();
        f.Begin(Scope with { TurnId = "next" });
        await f.DiscoverAsync();
        _ = await f.ObserveAsync();
        Assert.Single(f.Decisions);
        f.Owner.EndSession("agent", Scope.SessionId);
        await f.Turn.Completion;
        f.Choice = AppDecision.AllowAlways;
        f.Begin(Scope with { TurnId = "third" });
        await f.DiscoverAsync();
        _ = await f.ObserveAsync();
        Assert.Equal(2, f.Decisions.Count);
        var saved = Assert.Single(f.Owner.SavedApplications);
        await f.Turn.StopAsync();

        await using var second = new DesktopScenario();
        Assert.Throws<ComputerUseException>(() => second.Owner.RestoreGrant(saved with { ProfileId = "other" }));
        Assert.Throws<ComputerUseException>(() => second.Owner.RestoreGrant(saved with { HelperSha256 = new('B', 64) }));
        Assert.Throws<ComputerUseException>(() => second.Owner.RestoreGrant(saved with { AppId = "app:/../Other.app" }));
        second.Owner.RestoreGrant(saved);
        second.Begin(Scope with { TurnId = "fourth", SessionId = "new-session" });
        await second.DiscoverAsync();
        _ = await second.ObserveAsync();
        Assert.Empty(second.Decisions);
        await second.Turn.StopAsync();
        second.Owner.SetAgentEnabled("other", true);
        second.Begin(Scope with { AgentId = "other", TurnId = "fifth" });
        await second.DiscoverAsync();
        _ = await second.ObserveAsync();
        Assert.Single(second.Decisions);
        second.Owner.RevokeApplication(App);
        await second.Turn.Completion;
        Assert.Empty(second.Owner.SavedApplications);
    }

    [Fact]
    public async Task ApplicationLaunchRequiresDiscoveryAndSeparateLocalConsentAndNeverUsesHelperLaunch()
    {
        var input = new { action = "launch_app", app = App };
        await using var disabled = new DesktopScenario();
        disabled.Begin();
        await FailsAsync("unsupported_operation", () => disabled.Execute(input));
        Assert.Equal(0, disabled.Starts);
        await using var f = new DesktopScenario(launch: true);
        f.Begin();
        await FailsAsync("app_not_found", () => f.Execute(input));
        await f.DiscoverAsync(catalog: true);
        _ = await f.ObserveAsync();
        f.Choice = AppDecision.Deny;
        await FailsAsync("app_denied", () => f.Execute(input));
        Assert.Empty(f.Launched);
        f.Choice = AppDecision.AllowOnce;
        Assert.True((await f.Execute(input)).Success);
        var launched = Assert.Single(f.Launched);
        Assert.Equal("launch_app", launched.Action);
        Assert.Equal(NativeTestStream.Location, launched.Path);
        Assert.Equal(3, f.Decisions.Count);
        Assert.False(f.Wire.HasWrite);
        await FailsAsync("app_not_found", () => f.Execute(input));
    }
}
