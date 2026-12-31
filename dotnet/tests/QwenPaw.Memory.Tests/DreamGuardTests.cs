using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public sealed class DreamGuardTests : MemoryFixture
{
    private const string Source = "memory/2026-12-31/test.md";
    private const string Digest = "digest/wiki/runtime.md";

    private async Task<MemoryDocument> SourceNote(string body = "The runtime stores local history.")
    {
        var note = await Memory.SaveAsync(Source, "# Runtime\n" + body, cancellationToken: Ct);
        File.SetLastWriteTimeUtc(Path.Combine(Workspace.Root, Source), Time.UtcDateTime);
        return note;
    }

    private static DreamPlan Create(string title = "Runtime") =>
        new(DreamAction.Create, title, Content: "The runtime stores local history.");

    [Fact]
    public async Task LongDailyFilesKeepTheLatestAppendedEvidenceInTheBoundedPrompt()
    {
        await SourceNote("opening\n" + new string('a', 20000) + "\nlatest revision");
        DreamInput? seen = null;
        var report = await Memory.AutoDreamWithAsync(Day, (input, token) =>
        {
            seen = input;
            return Task.FromResult<DreamPlan?>(Create());
        }, cancellationToken: Ct);
        Assert.Single(report.Changes);
        Assert.NotNull(seen);
        Assert.StartsWith("opening", seen.Source.Text);
        Assert.EndsWith("latest revision", seen.Source.Text);
        Assert.InRange(seen.Source.Text.Length, 1, 12000);
    }

    [Fact]
    public async Task InvalidProposalHasNoCheckpointAndNextPassCanRetryIt()
    {
        await SourceNote();
        int calls = 0;
        var service = new MemoryService(Workspace, (prompt, token) => Task.FromResult(++calls == 1
            ? """{"action":"CREATE","action":"CORRECT","name":"Runtime","content":"Wrong"}"""
            : """{"action":"CREATE","name":"Runtime","content":"Local history."}"""), timeZone: TimeZoneInfo.Utc);
        var rejected = await service.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Single(rejected.Failures);
        Assert.Empty(rejected.Changes);
        Assert.Single(Workspace.ListMemory());
        var retried = await service.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Single(retried.Changes);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task StaleSourceDuringPlanningRejectsTheWriteAndKeepsTheEditedEvidence()
    {
        var original = await SourceNote();
        var report = await Memory.AutoDreamWithAsync(Day, async (_, token) =>
        {
            await Memory.SaveAsync(Source, "edited source", original.Revision, token);
            return Create();
        }, cancellationToken: Ct);
        Assert.Empty(report.Changes);
        Assert.Contains("changed", Assert.Single(report.Failures).Error);
        Assert.Equal("edited source", (await Memory.LoadAsync(Source, Ct)).Content);
        Assert.Single(Workspace.ListMemory());
    }

    [Fact]
    public async Task ConcurrentManualEditToTargetIsNotOverwritten()
    {
        await SourceNote();
        var prior = await Memory.SaveAsync(Digest, "# Runtime\nHand-authored text.", cancellationToken: Ct);
        var report = await Memory.AutoDreamWithAsync(Day, async (_, token) =>
        {
            await Memory.SaveAsync(Digest, "new manual content", prior.Revision, token);
            return new DreamPlan(DreamAction.Refine, "Runtime", Content: "extra detail", TargetPath: Digest);
        }, cancellationToken: Ct);
        Assert.Single(report.Failures);
        Assert.Empty(report.Changes);
        Assert.Equal("new manual content", (await Memory.LoadAsync(Digest, Ct)).Content);
    }

    [Fact]
    public async Task CancellationAfterPlanningDoesNotWriteOrCheckpointTheCurrentInput()
    {
        await SourceNote();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Memory.AutoDreamWithAsync(Day, async (_, token) =>
        {
            await stop.CancelAsync();
            return Create();
        }, cancellationToken: stop.Token));
        Assert.Single(Workspace.ListMemory());
        Assert.Single((await Memory.AutoDreamAsync(Day, cancellationToken: Ct)).Changes);
    }

    [Fact]
    public async Task SimultaneousPlannersCannotCommitTwoDifferentTopicsForTheSameSource()
    {
        await SourceNote();
        var other = new MemoryService(new WorkspaceService(Workspace.Root), timeZone: TimeZoneInfo.Utc);
        int ready = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<DreamPlan?> Plan(DreamInput input, CancellationToken token)
        {
            int number = Interlocked.Increment(ref ready);
            if (number == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return Create("Runtime " + number);
        }
        var results = await Task.WhenAll(Memory.AutoDreamWithAsync(Day, Plan, cancellationToken: Ct),
            other.AutoDreamWithAsync(Day, Plan, cancellationToken: Ct));
        var change = Assert.Single(results.SelectMany(r => r.Changes));
        Assert.Empty(results.SelectMany(r => r.Failures));
        Assert.Equal(1, results.Sum(r => r.Skipped));
        Assert.Equal(2, Workspace.ListMemory().Count);
        Assert.Equal(Source, Assert.Single(await Memory.DreamEvidenceAsync(change.Path, Ct)).Path);
    }

    [Fact]
    public async Task ForgedLinksMarkersExternalPathsAndInvalidActionsCannotWrite()
    {
        await SourceNote();
        var attempts = new[]
        {
            Create() with { TargetPath = "MEMORY.md" },
            Create() with { TargetPath = "memory/2026-12-31/test.md" },
            Create() with { TargetPath = "digest/wiki/../outside.md" },
            Create() with { TargetPath = "digest/wiki/another.md" },
            Create() with { Category = "private" },
            Create() with { Action = (DreamAction)9 },
            Create() with { Action = DreamAction.Correct },
            Create() with { Content = "<!-- /dream:auto -->" },
            Create() with { Content = "Invented [[memory/other.md]]" },
            Create() with { Content = "<img src='https://outside.invalid/x'>" },
            Create("[heading](https://outside.invalid)"),
            Create() with { Content = "password=not-a-real-password" },
            Create() with { Relations = [new DreamLink("digest/wiki/missing.md", "unknown")] }
        };
        foreach (var attempt in attempts)
        {
            var report = await Memory.AutoDreamWithAsync(Day, (_, _) => Task.FromResult<DreamPlan?>(attempt),
                cancellationToken: Ct);
            Assert.Single(report.Failures);
            Assert.Empty(report.Changes);
        }
        Assert.Single(Workspace.ListMemory());
        await Assert.ThrowsAsync<ArgumentException>(() => Memory.DreamEvidenceAsync(Source, Ct));
    }

    [Fact]
    public async Task FollowingEvidenceRequiresAnAcceptedSourceAndTheReviewedRevision()
    {
        var note = await SourceNote();
        Assert.Single((await Memory.AutoDreamAsync(Day, cancellationToken: Ct)).Changes);
        Assert.Equal(note.Content, (await Memory.ResolveDreamEvidenceAsync(Digest, Source, Ct)).Content);
        const string unrelated = "memory/2026-12-31/other.md";
        await Memory.SaveAsync(unrelated, "unrelated", cancellationToken: Ct);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Memory.ResolveDreamEvidenceAsync(Digest, unrelated, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Memory.ResolveDreamEvidenceAsync(Digest, "MEMORY.md", Ct));
        await Memory.SaveAsync(Source, "edited", note.Revision, Ct);
        await Assert.ThrowsAsync<MemoryConflictException>(() => Memory.ResolveDreamEvidenceAsync(Digest, Source, Ct));
    }

    [Fact]
    public async Task AReplacementSymlinkCannotRedirectAPlannedUpdate()
    {
        if (OperatingSystem.IsWindows()) return;
        await SourceNote();
        var protectedPath = Path.Combine(Workspace.Root, "untouched.md");
        await File.WriteAllTextAsync(protectedPath, "must stay unchanged", Ct);
        var report = await Memory.AutoDreamWithAsync(Day, (_, _) =>
        {
            var target = Path.Combine(Workspace.Root, Digest);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.CreateSymbolicLink(target, protectedPath);
            return Task.FromResult<DreamPlan?>(Create());
        }, cancellationToken: Ct);
        Assert.Single(report.Failures);
        Assert.Empty(report.Changes);
        Assert.Equal("must stay unchanged", await File.ReadAllTextAsync(protectedPath, Ct));
    }

    [Fact]
    public async Task DuplicateMarkersNeverAuthorizeReplacementOfExistingContent()
    {
        const string manual = "# Runtime\n<!-- dream:auto -->\nmanual details\n<!-- dream:auto -->";
        await Memory.SaveAsync(Digest, manual, cancellationToken: Ct);
        await SourceNote();
        var report = await Memory.AutoDreamAsync(Day, cancellationToken: Ct);
        Assert.Single(report.Failures);
        Assert.Empty(report.Changes);
        Assert.Equal(manual, (await Memory.LoadAsync(Digest, Ct)).Content);
    }

    [Fact]
    public async Task CredentialsInTheSourceNeverReachThePlannerOrAnErrorReport()
    {
        // A pre-existing file can be created by an external editor outside the guarded service.
        var path = Path.Combine(Workspace.Root, Source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "api_key=synthetic-secret-example", Ct);
        File.SetLastWriteTimeUtc(path, Time.UtcDateTime);
        int calls = 0;
        var report = await Memory.AutoDreamWithAsync(Day, (_, _) =>
        {
            calls++;
            return Task.FromResult<DreamPlan?>(Create());
        }, cancellationToken: Ct);
        Assert.Equal(0, calls);
        Assert.DoesNotContain("synthetic-secret-example", Assert.Single(report.Failures).Error);
        Assert.Empty(report.Changes);
    }

    [Fact]
    public async Task DigestSearchFiltersBeforeEmbeddingAndDoesNotPolluteOrdinarySearch()
    {
        await SourceNote("daily-private-content");
        const string privatePath = "digest/personal/preferences.md";
        const string included = "digest/wiki/storage.md";
        await Memory.SaveAsync(privatePath, "# Preferences\npersonal-private-content", cancellationToken: Ct);
        await Memory.SaveAsync(included, "# Storage\nVerify storage.", cancellationToken: Ct);
        await Memory.SaveAsync(Digest, "# Runtime\nStorage is local.\n" +
            $"Private subject [[{privatePath}]]\nSee [[{included}]]\n- [[{Source}]] — Secret title", cancellationToken: Ct);
        var input = new List<string>();
        var memory = new MemoryService(Workspace, embed: (text, token) =>
        {
            input.Add(text);
            return Task.FromResult(new float[] { 1, 0 });
        });
        var matches = await memory.SearchDigestAsync("storage", "wiki", cancellationToken: Ct);
        var hit = Assert.Single(matches, m => m.Path == Digest);
        Assert.Equal(included, Assert.Single(hit.Outlinks));
        Assert.Contains(Digest, Assert.Single(matches, m => m.Path == included).Inlinks);
        Assert.All(matches, m => Assert.StartsWith("digest/wiki/", m.Path));
        string all = string.Join('\n', input);
        Assert.DoesNotContain("private-content", all);
        Assert.DoesNotContain("Private subject", all);
        Assert.DoesNotContain("Secret title", all);
        Assert.DoesNotContain("personal/", all);
        Assert.Contains("Storage is local", all);
        var unrestricted = await memory.SearchAsync("personal-private-content", cancellationToken: Ct);
        Assert.Contains(unrestricted, m => m.Path == privatePath);
        Assert.Throws<ArgumentException>(() => { _ = memory.SearchDigestAsync("storage", "../memory", cancellationToken: Ct); });
    }
}
