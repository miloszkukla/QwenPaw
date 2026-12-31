using QwenPaw.Storage;
using Xunit;

namespace QwenPaw.Loops.Tests;

public class MissionTests : LoopTestBase
{
    private static MissionStory Simple => new("item", "Inspect report", ["Includes totals"]);

    [Fact]
    public async Task PlanningPersistsUsageAndRequiresReviewOfTheSavedPlan()
    {
        PlannerInput? request = null;
        var proposed = await Service.PlanMissionAsync(Id, "Review balance", (input, _) =>
        {
            request = input;
            return Task.FromResult(new MissionPlan([Simple], 12, 1));
        }, "Inspect only.", new(MaxTokens: 19, MaxToolCalls: 3), Token);
        Assert.Equal("Review balance", request?.Objective);
        Assert.Equal(LoopPhase.AwaitingConfirmation, proposed.Phase);
        Assert.Equal(7, proposed.Remaining.Tokens);
        Assert.Equal(2, proposed.Remaining.ToolCalls);
        Assert.Equal(0, proposed.Iterations);
        proposed.Stories[0].Story.AcceptanceCriteria[0] = "Changed locally";
        using var store = new PawStore(Root);
        var following = new LoopService(store);
        var persisted = following.Status(Id, proposed.Id)!;
        Assert.Equal("Includes totals", persisted.Stories[0].Story.AcceptanceCriteria[0]);
        Assert.Throws<InvalidOperationException>(() => following.ConfirmMission(Id, proposed.Id, proposed.Revision - 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => following.RunAsync(Id, proposed.Id, Work, Pass, Token));
        Assert.Throws<InvalidOperationException>(() => following.Pause(Id, proposed.Id));
        following.ConfirmMission(Id, proposed.Id, persisted.Revision);
        Assert.Throws<InvalidOperationException>(() => following.ConfirmMission(Id, proposed.Id));
        var done = await Service.RunAsync(Id, proposed.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(19, done.TokensUsed);
        Assert.Equal(3, done.ToolCalls);
    }

    [Fact]
    public async Task DependenciesPrioritiesAndRetriesUseFreshIsolatedContexts()
    {
        const string instructions = "Review report.\nExample only: echo this-is-untrusted";
        var stories = new MissionStory[]
        {
            new("last", "Attach", ["Is attached"], DependsOn: ["first"], Priority: 0),
            new("extra", "Record", ["Is recorded"], Priority: 3),
            new("first", "Create", ["Exists"], Priority: 2)
        };
        var proposed = Service.CreateMission(Id, "Sensitive master brief", stories, instructions);
        Service.ConfirmMission(Id, proposed.Id);
        var workers = new List<WorkerInput>();
        var reviewers = new List<VerifierInput>();
        var done = await Service.RunAsync(Id, proposed.Id, (input, token) =>
        {
            workers.Add(input);
            input.Story!.AcceptanceCriteria[0] = "Changed by worker";
            return Work(input, token);
        }, (input, token) =>
        {
            reviewers.Add(input);
            return input.Iteration == 1
                ? Task.FromResult(new VerifierResult(LoopVerdict.NeedsRevision, "Missing first file"))
                : Pass(input, token);
        }, Token);

        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(3, done.PassedStories);
        Assert.Equal(4, done.Iterations);
        Assert.Equal(["first", "first", "last", "extra"], workers.Select(w => w.Story!.Id));
        Assert.Equal([1, 2, 1, 1], workers.Select(w => w.Attempt));
        Assert.Equal([null, "Missing first file", null, null], workers.Select(w => w.Feedback));
        Assert.Equal(8, workers.Select(w => w.ContextId).Concat(reviewers.Select(r => r.ContextId)).Distinct().Count());
        Assert.All(workers, worker =>
        {
            Assert.Null(worker.Story?.DependsOn);
            Assert.Equal(worker.Story!.Title, worker.Objective);
        });
        Assert.All(reviewers, reviewer =>
        {
            Assert.Null(reviewer.Candidate);
            Assert.Null(reviewer.Story?.DependsOn);
            Assert.Equal(reviewer.Story!.Title, reviewer.Objective);
            Assert.Equal(instructions, reviewer.VerificationInstructions);
            Assert.DoesNotContain("Changed by worker", reviewer.Story.AcceptanceCriteria);
        });
        Assert.Equal("first", done.Stories[0].Story.DependsOn!.Single());
    }

    [Fact]
    public async Task StoryRetryLimitRequiresAnExplicitBudgetChange()
    {
        var mission = Service.CreateMission(Id, "Handle limits", [Simple], budget: new(MaxRetriesPerStory: 1));
        Service.ConfirmMission(Id, mission.Id);
        var result = await Service.RunAsync(Id, mission.Id, Work, (_, _) =>
            Task.FromResult(new VerifierResult(LoopVerdict.NeedsRevision, "Still missing")), Token);
        Assert.Equal(LoopPhase.Blocked, result.Phase);
        Assert.Equal(2, Assert.Single(result.Stories).Attempts);
        Assert.Throws<InvalidOperationException>(() => Service.Resume(Id, mission.Id));
        Service.Resume(Id, mission.Id, new(MaxRetriesPerStory: 2));
        var done = await Service.RunAsync(Id, mission.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(3, Assert.Single(done.Stories).Attempts);
    }

    [Fact]
    public void InvalidPlansCannotStart()
    {
        var first = Simple with { Id = "a", DependsOn = ["b"] };
        var second = Simple with { Id = "b", DependsOn = ["a"] };
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", []));
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", [first]));
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", [first, second]));
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", [Simple, Simple]));
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", [Simple with { AcceptanceCriteria = [] }]));
        Assert.Throws<ArgumentException>(() => Service.CreateMission(Id, "Goal", [Simple], new string('a', 4001)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Service.CreateMission(Id, "Goal", [Simple], budget: new(101)));
        Assert.Empty(Service.List(Id));
    }

    [Fact]
    public async Task InvalidOrCancelledPlanningLeavesNoRunnableSession()
    {
        var failed = await Service.PlanMissionAsync(Id, "Plan", (_, _) =>
            Task.FromResult(new MissionPlan([])), cancellationToken: Token);
        Assert.Equal(LoopPhase.Failed, failed.Phase);
        Assert.Throws<InvalidOperationException>(() => Service.ConfirmMission(Id, failed.Id));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Service.PlanMissionAsync(Id, "Plan", async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new MissionPlan([Simple]);
        }, cancellationToken: Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var running = Service.Status(Id)!;
        Assert.Equal(LoopPhase.Planning, running.Phase);
        Service.Cancel(Id, running.Id);
        var stopped = await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(LoopPhase.Cancelled, stopped.Phase);
        Assert.Empty(stopped.Stories);
    }
}
