using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor.Tests;

public sealed class RunTests : AdvisorFixture
{
    [Fact]
    public async Task OneOpeningPlanUsesAnOrdinaryPairAndTheNextTurnKeepsIt()
    {
        var session = Session();
        var model = new Model("Compare declared totals with computed totals.", "Check the grouping column.");
        var run = session.StartRun(Enabled, model.Ask, "report.csv 123", "Keep all daily figures.");
        var user = User();
        ToolDefinition[] tools = [new("read_file", "Read a file", "hidden-schema"), AdvisorRun.ConsultTool];
        var plan = await run.BeforeStepAsync([user], tools);
        Assert.True(plan!.Inject);
        Assert.Equal(AdvisorPurpose.Plan, plan.Purpose);
        Assert.Equal(AdvisorVerdict.None, plan.Verdict);
        Assert.Equal("fixture", plan.Model);
        Assert.Equal(new TokenUsage(10, 4, 1), plan.Usage);
        Assert.Equal(2, plan.Messages.Length);
        Assert.Equal(Role.Assistant, plan.Messages[0].Role);
        var call = Assert.Single(plan.Messages[0].ToolCalls!);
        Assert.Equal("consult_advisor", call.Name);
        Assert.DoesNotContain(TaskText, call.Arguments);
        Assert.Equal(Role.Tool, plan.Messages[1].Role);
        Assert.Equal(call.Id, plan.Messages[1].ToolCallId);
        Assert.Equal(plan.Text, plan.Messages[1].Text);
        Assert.Equal(plan.Text, session.Plan);
        Assert.Equal(0, session.ConsultsUsed);
        Assert.Null(await run.BeforeStepAsync([user], tools));
        Assert.Null(await run.BeforeStepAsync([user, .. plan.Messages], tools));
        var request = Assert.Single(model.Requests);
        Assert.Equal([Role.System, Role.User], request.Messages.Select(m => m.Role));
        Assert.Contains(TaskText, request.Prompt);
        Assert.Contains("read_file", request.Prompt);
        Assert.Contains("report.csv 123", request.Prompt);
        Assert.Contains("Keep all daily figures.", request.System);
        Assert.DoesNotContain("hidden-schema", request.Prompt);
        Assert.DoesNotContain("consult_advisor", request.Prompt);
        var next = session.StartRun(Enabled, model.Ask);
        Assert.Null(await next.BeforeStepAsync([user, .. plan.Messages, User("Investigate the last week.")], tools));
        var answer = await next.ConsultAsync(Question());
        Assert.False(answer.IsError);
        Assert.Contains("grouping column", answer.Text);
        var follow = model.Requests.Last();
        Assert.Equal(AdvisorPurpose.Consult, follow.Purpose);
        Assert.Contains("Investigate the last week.", follow.Prompt);
        Assert.Equal(1, follow.Prompt.Split(plan.Text).Length - 1);
        Assert.Equal(2, session.Transcript.Exchanges.Count);
    }

    [Fact]
    public async Task PlanWaitsForARealRequestAndExcludesSyntheticContinuations()
    {
        var model = new Model("Plan A");
        var run = Session().StartRun(Enabled, model.Ask);
        ChatMessage[] history = [new(Role.System, "hidden"), User("continue") with { ContextTag = "scroll_memory" }];
        Assert.Null(await run.BeforeStepAsync(history, []));
        Assert.Empty(model.Requests);
        Assert.NotNull(await run.BeforeStepAsync([.. history, User()], []));
        var request = Assert.Single(model.Requests);
        Assert.DoesNotContain("hidden", request.Prompt);
        Assert.DoesNotContain("continue", request.Prompt);
    }

    [Fact]
    public async Task FailuresFromBeforeTheRunAndRepeatedRefreshesNeverFireAgain()
    {
        var model = new Model("ADJUST\nUse a different input.");
        var run = Session().StartRun(Enabled with { PlanEnabled = false }, model.Ask);
        ChatMessage[] older = [User(), Failure("a"), Failure("b"), Failure("c")];
        Assert.Null(await run.BeforeStepAsync(older, []));
        ChatMessage[] one = [.. older, Failure("1")];
        for (int i = 0; i < 10; i++)
            Assert.Null(await run.BeforeStepAsync(one.Select(m => m with { Id = Guid.NewGuid().ToString("N") }).ToArray(), []));
        Assert.Null(await run.BeforeStepAsync([.. one, Failure("2")], []));
        ChatMessage[] three = [.. one, Failure("2"), Failure("3"), Failure("4"), Failure("5"), Failure("6")];
        var decision = await run.BeforeStepAsync(three, []);
        Assert.True(decision!.Inject);
        Assert.Equal(AdvisorVerdict.Adjust, decision.Verdict);
        Assert.Equal("consult_advisor_followup", decision.Messages[1].ToolName);
        Assert.Equal("ADJUST\nUse a different input.", decision.Messages[1].Text);
        Assert.Equal(1, run.Interventions);
        Assert.Null(await run.BeforeStepAsync(three, []));
        Assert.Null(await run.BeforeStepAsync([.. three, .. decision.Messages, Failure("x", "consult_advisor")], []));
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task CanonicalArgumentsAndMessagesReachTheFollowupPrompt()
    {
        var model = new Model("Plan it.", "CONTINUE");
        var run = Session().StartRun(Enabled with { Intervention = new(ConsecutiveFailures: 2) }, model.Ask);
        var user = User();
        var plan = await run.BeforeStepAsync([user], []);
        var calls = new ChatMessage(Role.Assistant, "I checked.",
            [new("1", "read_file", """{"a":"one","b":2}"""), new("2", "read_file", """{"b":2,"a":"one"}""")]);
        var decision = await run.BeforeStepAsync([user, .. plan!.Messages, calls, Failure("1"), Failure("2")], []);
        Assert.Equal(AdvisorVerdict.Continue, decision!.Verdict);
        Assert.Equal("stuck", decision.Trigger!.Severity);
        Assert.Empty(decision.Messages);
        Assert.False(decision.Inject);
        var prompt = model.Requests.Last().Prompt;
        Assert.Contains("same call", prompt);
        Assert.Contains("Plan it.", prompt);
        Assert.Contains("I checked.", prompt);
        Assert.Contains("read_file", prompt);
        Assert.Contains("No such item", prompt);
        Assert.Contains("FAILED", prompt);
    }

    [Theory]
    [InlineData("CONTINUE", AdvisorVerdict.Continue)]
    [InlineData(" **CONTINUE** ", AdvisorVerdict.Continue)]
    [InlineData("CONTINUE\nNo change", AdvisorVerdict.Continue)]
    [InlineData("ADJUST\nChange direction.", AdvisorVerdict.Adjust)]
    [InlineData("**ADJUST**\n\nLook elsewhere", AdvisorVerdict.Adjust)]
    [InlineData("adjust\r\nTry again", AdvisorVerdict.Adjust)]
    [InlineData("ADJUST", AdvisorVerdict.Invalid)]
    [InlineData("ADJUST\n   ", AdvisorVerdict.Invalid)]
    [InlineData("ADJUST — inline body", AdvisorVerdict.Invalid)]
    [InlineData("CONTINUE ADJUST", AdvisorVerdict.Invalid)]
    [InlineData("Try something different.", AdvisorVerdict.Invalid)]
    [InlineData("", AdvisorVerdict.Invalid)]
    public void VerdictMustBeAloneOnTheFirstLine(string reply, AdvisorVerdict expected) =>
        Assert.Equal(expected, AdvisorPrompts.ParseFollowup(reply));

    [Fact]
    public async Task InvalidVerdictsRetryTheSamePromptAndAccumulateUsage()
    {
        var model = new Model("first", "ADJUST", "ADJUST\nInspect the input headers.");
        var run = Session().StartRun(Immediate, model.Ask);
        await run.BeforeStepAsync([User()], []);
        var decision = await run.BeforeStepAsync([Failure("one")], []);
        Assert.Equal(AdvisorVerdict.Adjust, decision!.Verdict);
        Assert.Equal(3, decision.Attempts);
        Assert.Equal(new TokenUsage(30, 12, 3), decision.Usage);
        Assert.Equal([1, 2, 3], model.Requests.Select(r => r.Attempt));
        Assert.Single(model.Requests.Select(r => r.Prompt).Distinct());
        Assert.True(decision.Inject);
        Assert.Equal(1, run.Interventions);
    }

    [Fact]
    public async Task ClippingCannotConvertWhitespaceOrAnInlineVerdictIntoAdvice()
    {
        string whitespace = new string(' ', 25000);
        var model = new Model(whitespace, whitespace, whitespace,
            "ADJUST\n" + whitespace, "ADJUST" + whitespace + "inline", whitespace);
        var session = Session();
        var run = session.StartRun(Immediate with { PlanEnabled = true }, model.Ask);
        var plan = await run.BeforeStepAsync([User()], []);
        Assert.Equal(AdvisorVerdict.Failed, plan!.Verdict);
        Assert.False(plan.Inject);
        Assert.Empty(session.Plan);
        var decision = await run.BeforeStepAsync([User(), Failure("one")], []);
        Assert.Equal(AdvisorVerdict.Invalid, decision!.Verdict);
        Assert.False(decision.Inject);
        Assert.Equal(6, model.Requests.Count);
    }

    [Fact]
    public async Task PersistentlyInvalidOrUnavailableReviewsAreNeverInjected()
    {
        var model = new Model("unstructured reply", "ADJUST", "wrong", "throw");
        var session = Session();
        var run = session.StartRun(Immediate, model.Ask);
        await run.BeforeStepAsync([User()], []);
        var invalid = await run.BeforeStepAsync([Failure("one")], []);
        Assert.Equal(AdvisorVerdict.Invalid, invalid!.Verdict);
        Assert.False(invalid.Inject);
        Assert.Equal(3, invalid.Attempts);
        var failed = await run.BeforeStepAsync([Failure("one"), Failure("two")], []);
        Assert.Equal(AdvisorVerdict.Failed, failed!.Verdict);
        Assert.False(failed.Inject);
        Assert.Equal(1, failed.Attempts);
        Assert.DoesNotContain("private-model-credential", JsonSerializer.Serialize(session.Transcript));
        Assert.Equal(2, run.Interventions);
    }

    [Fact]
    public async Task OpeningFailuresBackOffAndOnlyRetryAgainOnTheNextRun()
    {
        var clock = new RetryClock();
        var session = new AdvisorSession("agent", "chat", clock: clock);
        var model = new Model("throw", "throw", "throw", "ready");
        var run = session.StartRun(Enabled, model.Ask);
        var failed = await run.BeforeStepAsync([User()], []);
        Assert.False(failed!.Inject);
        Assert.Equal(AdvisorVerdict.Failed, failed.Verdict);
        Assert.NotNull(run.PlanError);
        Assert.Empty(session.Plan);
        Assert.Equal([2d, 4d], clock.Pauses.Select(t => t.TotalSeconds));
        Assert.Null(await run.BeforeStepAsync([User()], []));
        var next = session.StartRun(Enabled, model.Ask);
        Assert.True((await next.BeforeStepAsync([User()], []))!.Inject);
        Assert.Null(next.PlanError);
        Assert.Equal("ready", session.Plan);
        Assert.Equal(4, model.Requests.Count);
    }

    [Fact]
    public async Task PlanRetriesStopAfterTheFirstAvailableAnswer()
    {
        var model = new Model("throw", "ready", "another");
        var run = Session().StartRun(Enabled, model.Ask);
        var answer = await run.BeforeStepAsync([User()], []);
        Assert.Equal("ready", answer!.Text);
        Assert.Equal(2, answer.Attempts);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task AllThreeFeaturesAndTheAgentSwitchAreRespected()
    {
        var model = new Model("unexpected");
        foreach (var options in new[] { new AdvisorOptions(), Enabled with
                 { PlanEnabled = false, FollowupEnabled = false, OnDemandEnabled = false } })
        {
            var run = Session().StartRun(options, model.Ask);
            Assert.Null(await run.BeforeStepAsync([User()], []));
            Assert.Null(await run.BeforeStepAsync([User(), Failure("x"), Failure("y"), Failure("z")], []));
            Assert.False(run.CanConsult);
            Assert.Contains("disabled", (await run.ConsultAsync(Question())).Text);
        }
        Assert.Empty(model.Requests);
    }
}