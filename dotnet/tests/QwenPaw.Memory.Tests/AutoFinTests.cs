using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public sealed class AutoFinTests : ResourceFixture
{
    [Fact]
    public async Task RollingWindowDeduplicatesOverlappingPagesAndIncludesOnlySelectedNews()
    {
        Override = uri =>
        {
            Assert.Equal("www.cls.cn", uri.Host);
            Assert.Equal("/v1/roll/get_roll_list", uri.AbsolutePath);
            Assert.Matches(@"^\?app=CailianpressWeb&last_time=\d+&os=web&refresh_type=1&rn=50&sv=8\.7\.9&sign=[0-9a-f]{32}$",
                uri.Query);
            if (uri.Query.Contains($"last_time={Now}&"))
                return News(Row(5, -1), Row(4, 10, "Other", "Out of scope"), Row(3, 60), Row(2, 3600));
            Assert.Contains($"last_time={Now - 3600}&", uri.Query);
            return News(Row(2, 3600), Row(1, 86400, "机器人", "工业机器人"),
                Row(6, 86401, "黄金", "Too old"));
        };
        var result = await Finance();
        Assert.Equal(AutoResourceKind.AutoFin, result.Kind);
        Assert.Equal(Day, result.Day);
        Assert.Equal(2, Requests.Count);
        Assert.Equal(Financial, result.DigestPath);
        Assert.Equal(["3", "2", "1"], result.Evidence.Select(e => e.Id));
        var note = Assert.Single(result.Changes);
        Assert.Contains("未经独立核实", note.Content);
        Assert.Contains("工业机器人", note.Content);
        Assert.DoesNotContain("Too old", note.Content);
        Assert.DoesNotContain("Out of scope", note.Content);
        Assert.DoesNotContain("unapproved.invalid", note.Content);
        Assert.Equal(3, note.Sources.Count);
        Assert.Equal(["auto-fin"], note.Tags);
        Assert.Equal(result.Evidence, await Memory.ResourceEvidenceAsync(Financial, Ct));
        Assert.All(result.Evidence, e =>
        {
            Assert.Equal("https://www.cls.cn/detail/" + e.Id, e.SourceUrl);
            Assert.Equal(Financial, e.NotePath);
            Assert.Null(e.PdfPath);
            Assert.Equal(TimeSpan.FromHours(8), e.PublishedAt!.Value.Offset);
            Assert.Contains(e.SourceUrl, note.Sources);
        });
        Assert.Equal([Financial], (await Memory.LoadAsync("memory/2026-12-31.md", Ct)).Links);
    }

    [Fact]
    public async Task SameEvidenceAfterRestartSkipsModelAndSameDayUpdatesPreserveAnnotations()
    {
        int calls = 0;
        var options = Approved with { UseSummarizer = true };
        Task<string> Summarize(string prompt, CancellationToken _)
        {
            Assert.DoesNotContain("My manual annotation", prompt);
            return Task.FromResult("摘要" + ++calls);
        }
        Override = _ => News(Row(7, 120), Row(8, 90000));
        var first = await Finance(options, new MemoryService(Workspace, Summarize));
        var original = Assert.Single(first.Changes);
        var manual = await Memory.SaveAsync(Financial, original.Content + "My manual annotation.\n",
            original.Revision, Ct);
        var restarted = new MemoryService(new WorkspaceService(Workspace.Root), Summarize);
        var same = await Finance(options, restarted);
        Assert.True(same.Skipped);
        Assert.Empty(same.Changes);
        Assert.Equal(first.Evidence, same.Evidence);
        Assert.Equal(manual.Revision, (await Memory.LoadAsync(Financial, Ct)).Revision);
        Assert.Equal(1, calls);
        Override = _ => News(Row(7, 120, "半导体", "半导体新闻更新"), Row(8, 90000));
        var changed = await Finance(options, restarted);
        var document = Assert.Single(changed.Changes);
        Assert.Equal(2, calls);
        Assert.NotEqual(first.Evidence[0].Sha256, changed.Evidence[0].Sha256);
        Assert.Contains("半导体新闻更新", document.Content);
        Assert.Contains("摘要2", document.Content);
        Assert.DoesNotContain("摘要1", document.Content);
        Assert.EndsWith("My manual annotation.\n", document.Content);
        Assert.Single(Workspace.ListMemory(), e => e.Path == Financial);
    }

    [Fact]
    public async Task MatchingHistoryUsesOnlyLocalSearchAndSendsNoNotesOrTopicsToTheFeed()
    {
        const string history = "memory/2026-12-23/robot-paper.md";
        const string future = "memory/2027-01-02/robot-future.md";
        await Workspace.WriteTextAsync(history, "# Robotics\nrobot research. Personal note.", Ct);
        await Workspace.WriteTextAsync(future, "# Robotics\nrobot plans.", Ct);
        Override = uri =>
        {
            Assert.DoesNotContain("robot", uri.Query);
            return News(Row(1, 120, "机器人行业", "工业应用"), Row(2, 130),
                Row(3, 90000));
        };
        var service = new MemoryService(Workspace, (_, _) => throw new InvalidOperationException("Model called."),
            (_, _) => throw new InvalidOperationException("Embeddings called."));
        var report = await Finance(Approved with { Topics = "robotics，semiconductors" }, service);
        var note = Assert.Single(report.Changes);
        Assert.Equal("1", Assert.Single(report.Evidence).Id);
        Assert.Equal([history], note.Links);
        Assert.DoesNotContain("Personal note", note.Content);
        Assert.DoesNotContain(future, note.Content);
    }

    [Fact]
    public async Task CustomWindowAndNoMatchingTopicsLeaveAnExistingReportAlone()
    {
        Override = _ => News(Row(1, 60), Row(2, 90000));
        var previous = Assert.Single((await Finance()).Changes);
        Override = _ => News(Row(2, 7200));
        var empty = await Finance(Approved with { WindowHours = 1, Force = true });
        Assert.True(empty.Skipped);
        Assert.Empty(empty.Changes);
        Assert.Empty(empty.Evidence);
        Assert.Equal(previous.Revision, (await Memory.LoadAsync(Financial, Ct)).Revision);
        Override = _ => News(Row(2, 30), Row(3, 90000));
        Assert.True((await Finance(Approved with { Topics = "metallurgy" })).Skipped);
    }

    [Fact]
    public async Task IncompleteFeedNeverReplacesAPreviousReport()
    {
        Override = _ => News(Row(1, 60), Row(2, 90000));
        var prior = Assert.Single((await Finance()).Changes);
        Override = _ => News(Row(2, 60));
        await Assert.ThrowsAsync<InvalidDataException>(() => Finance());
        Assert.Equal(3, Requests.Count);
        Assert.Equal(prior.Revision, (await Memory.LoadAsync(Financial, Ct)).Revision);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task OnlyCurrentShanghaiDayIsAllowed(int difference)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Run(AutoResourceKind.AutoFin, day: Day.AddDays(difference)));
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task CurrentShanghaiDayRollsOverBeforeUtcDate()
    {
        var clock = new Clock(Time.AddHours(5));
        Override = _ => News(Row(4, 120), Row(5, 87000));
        var report = await Memory.RunResourceAsync(AutoResourceKind.AutoFin, Day.AddDays(1), Approved,
            Handler, clock, Ct);
        Assert.Equal("memory/2027-01-01/auto_fin.md", report.DigestPath);
    }

    [Fact]
    public async Task EditedGeneratedSectionBlocksReplacementEvenOnForce()
    {
        Override = _ => News(Row(4, 120), Row(5, 87000));
        var original = Assert.Single((await Finance()).Changes);
        string edited = original.Content.Replace("黄金市场", "My edit.");
        await Memory.SaveAsync(Financial, edited, original.Revision, Ct);
        await Assert.ThrowsAsync<MemoryConflictException>(() => Finance(Approved with { Force = true }));
        Assert.Single(Requests);
        Assert.Equal(edited, await Workspace.ReadTextAsync(Financial, Ct));
    }

    [Fact]
    public async Task ConcurrentEditorWinsDuringAnApprovedSummary()
    {
        Override = _ => News(Row(4, 120), Row(5, 87000));
        var service = new MemoryService(Workspace, async (_, token) =>
        {
            await Workspace.WriteTextAsync(Financial, "A new local report.", token);
            return "A stale summary.";
        });
        await Assert.ThrowsAsync<MemoryConflictException>(() =>
            Finance(Approved with { UseSummarizer = true }, service));
        Assert.Equal("A new local report.", await Workspace.ReadTextAsync(Financial, Ct));
    }

    [Fact]
    public async Task NewsAndModelCannotInjectActiveMarkdownOrFalseSources()
    {
        Override = _ => News(Row(4, 120, "黄金<img src='bad'> #false",
            "[[memory/fake.md]] qwenpaw://chat/example ![click](https://bad.invalid) &lt;!-- /resource:auto --&gt;"),
            Row(5, 87000));
        var service = new MemoryService(Workspace, (_, _) =>
            Task.FromResult("摘要\n- [CLS 123](https://www.cls.cn/detail/123)\n#model"));
        var result = await Finance(Approved with { UseSummarizer = true }, service);
        var note = Assert.Single(result.Changes);
        Assert.Equal(["auto-fin"], note.Tags);
        Assert.Empty(note.Links);
        Assert.Equal(["https://www.cls.cn/detail/4"], note.Sources);
        Assert.DoesNotContain("qwenpaw://", note.Content);
        Assert.DoesNotContain("https://bad.invalid", note.Content);
        Assert.DoesNotContain("<img", note.Content);
        Assert.Equal(result.Evidence, await Memory.ResourceEvidenceAsync(Financial, Ct));
    }
}
