using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public sealed class AutoDreamTests : MemoryFixture
{
    private const string Topic = "Production release procedure";
    private const string Digest = "digest/procedure/production-release-procedure.md";

    private async Task<MemoryDocument> Daily(string path, string content, DateOnly? modified = null, string name = Topic)
    {
        var note = await Memory.SaveAsync(path, $"# {name}\n\n{content}", cancellationToken: Ct);
        SetTime(path, modified ?? Day);
        return note;
    }

    private void SetTime(string path, DateOnly modified) =>
        File.SetLastWriteTimeUtc(Path.Combine(Workspace.Root, path),
            modified.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));

    private async Task<DreamChange> Evolve(DreamAction expected)
    {
        var report = await Memory.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Empty(report.Failures);
        var change = Assert.Single(report.Changes);
        Assert.Equal(expected, change.Action);
        Assert.Equal(Digest, change.Path);
        return change;
    }

    [Fact]
    public async Task FourActionsKeepThePriorEvidenceAndPreserveUserEditsAndDailyNotes()
    {
        var first = await Daily("memory/2026-12-28/staging.md", "Always validate staging before release.");
        Assert.Equal(1, (await Evolve(DreamAction.Create)).EvidenceCount);
        var original = await Memory.LoadAsync(Digest, Ct);
        const string manual = "\n## My own notes\nKeep the original incident log.\n";
        await Memory.SaveAsync(Digest, original.Content + manual, original.Revision, Ct);

        var second = await Daily("memory/2026-12-29/repeat.md", "Always validate staging before release.");
        Assert.Equal(2, (await Evolve(DreamAction.Corroborate)).EvidenceCount);
        var corroborated = await Memory.LoadAsync(Digest, Ct);
        Assert.Equal(2, corroborated.Content.Split("Always validate staging").Length);

        var third = await Daily("memory/2026-12-30/refine.md", "Include risks and rollback steps in the notes.");
        Assert.Equal(3, (await Evolve(DreamAction.Refine)).EvidenceCount);
        var refined = await Memory.LoadAsync(Digest, Ct);
        Assert.Contains("Always validate staging", refined.Content);
        Assert.Contains("risks and rollback", refined.Content);

        var fourth = await Daily("memory/2026-12-31/exception.md",
            "Correction: Validate staging except for an approved emergency hotfix. Document risks and rollback.");
        Assert.Equal(4, (await Evolve(DreamAction.Correct)).EvidenceCount);
        var corrected = await Memory.LoadAsync(Digest, Ct);
        Assert.DoesNotContain("Always validate staging", corrected.Content);
        Assert.Contains("approved emergency hotfix", corrected.Content);
        Assert.EndsWith(manual, corrected.Content);
        Assert.Equal(4, corrected.Links.Count);
        var sources = await Memory.DreamEvidenceAsync(Digest, Ct);
        Assert.Equal([DreamAction.Create, DreamAction.Corroborate, DreamAction.Refine, DreamAction.Correct],
            sources.Select(e => e.Action));
        foreach (var note in new[] { first, second, third, fourth })
        {
            Assert.Contains(note.Path, corrected.Links);
            Assert.Equal(note.Revision, sources.Single(e => e.Path == note.Path).Revision);
            Assert.Equal(note.Content, (await Memory.LoadAsync(note.Path, Ct)).Content);
        }
    }

    [Fact]
    public async Task ChangedSourceGetsANewRevisionAndRestartDoesNotPlanUnchangedNotesAgain()
    {
        var source = await Daily("memory/2026-12-31/change.md", "Review the smoke test.");
        await Evolve(DreamAction.Create);
        var restarted = new MemoryService(new WorkspaceService(Workspace.Root), timeZone: TimeZoneInfo.Utc);
        var calls = 0;
        Task<DreamPlan?> Plan(DreamInput input, CancellationToken token)
        {
            calls++;
            Assert.True(Assert.Single(input.Candidates).SameSource);
            return Task.FromResult<DreamPlan?>(new(DreamAction.Refine, Topic, "procedure", "Check the rollback step.", Digest));
        }

        Assert.Empty((await restarted.AutoDreamWithAsync(Day, Plan, cancellationToken: Ct)).Changes);
        Assert.Equal(0, calls);
        var changed = await Memory.SaveAsync(source.Path, source.Content + "\nCheck the rollback step.", source.Revision, Ct);
        SetTime(source.Path, Day);
        var updated = await restarted.AutoDreamWithAsync(Day, Plan, cancellationToken: Ct);
        Assert.Single(updated.Changes);
        Assert.Equal(changed.Revision, Assert.Single(await restarted.DreamEvidenceAsync(Digest, Ct)).Revision);
        Assert.Empty((await restarted.AutoDreamWithAsync(Day, Plan, cancellationToken: Ct)).Changes);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DateWindowUsesModificationDateAndAcceptsOnlyFiveNewUnitsPerPass()
    {
        await Daily("memory/2026-12-20/old.md", "old", Day.AddDays(-2), "Old evidence");
        await Daily("memory/2026-12-31/future.md", "later", Day.AddDays(1), "Future evidence");
        await Daily("memory/2026-11-02/edited.md", "updated yesterday", Day.AddDays(-1), "Revisited");
        for (int i = 0; i < 5; i++)
            await Daily($"memory/2026-12-31/note-{i}.md", $"detail {i}", name: $"Topic {i}");
        var first = await Memory.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Equal(5, first.Changes.Count);
        Assert.Equal("memory/2026-11-02/edited.md", first.Changes[0].SourcePath);
        var next = await Memory.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Equal("memory/2026-12-31/note-4.md", Assert.Single(next.Changes).SourcePath);
        Assert.Equal(5, next.Skipped);
        Assert.Empty((await Memory.AutoDreamAsync(Day, cancellationToken: Ct)).Changes);
        Assert.Equal(6, Workspace.ListMemory().Count(e => e.Path.StartsWith("digest/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CaptureIndexIsExcludedAndOriginalConversationLinksStayInTheDailyNote()
    {
        var source = Assert.Single(await Memory.CaptureAsync(Chat, [User("I prefer plain reports")], Ct));
        SetTime(source.Path, Day);
        SetTime("memory/2026-12-31.md", Day);
        var report = await Memory.AutoDreamAsync(Day, cancellationToken: Ct);
        var change = Assert.Single(report.Changes);
        Assert.Equal(source.Path, change.SourcePath);
        Assert.StartsWith("digest/personal/", change.Path);
        Assert.Contains(source.Path, (await Memory.LoadAsync(change.Path, Ct)).Links);
        Assert.NotEmpty((await Memory.LoadAsync(source.Path, Ct)).Sources);
        Assert.DoesNotContain("qwenpaw://", (await Memory.LoadAsync(change.Path, Ct)).Content);
    }

    [Fact]
    public async Task StructuredPlannerUsesKnownCandidatesAndCreatesContextualBacklinks()
    {
        const string dependency = "digest/procedure/rollback.md";
        await Memory.SaveAsync(dependency, "# Rollback\nVerify rollback after release.", cancellationToken: Ct);
        await Daily("memory/2026-12-31/topic.md", "Check rollback before the production release.");
        var requests = new List<string>();
        var memory = new MemoryService(Workspace, (prompt, token) =>
        {
            requests.Add(prompt);
            return Task.FromResult("""
                {
                  "action":"CREATE","category":"procedure","name":"Production release procedure",
                  "content":"Check rollback before the release.",
                  "relations":[{"path":"digest/procedure/rollback.md","relation":"depends_on",
                    "context":"Verify that the rollback plan can be executed."}]
                }
                """);
        }, timeZone: TimeZoneInfo.Utc);
        var report = await memory.AutoDreamAsync(Day, "release safety", Ct);
        Assert.Empty(report.Failures);
        Assert.Equal(Digest, Assert.Single(report.Changes).Path);
        var prompt = Assert.Single(requests);
        Assert.Contains("release safety", prompt);
        Assert.Contains(dependency, prompt);
        var node = await memory.LoadAsync(Digest, Ct);
        Assert.Contains("depends_on:: [[digest/procedure/rollback.md]]", node.Content);
        Assert.Contains(Digest, await memory.BacklinksAsync(dependency, Ct));
        Assert.Empty((await memory.AutoDreamAsync(Day, cancellationToken: Ct)).Changes);
        Assert.Single(requests);
    }
}
