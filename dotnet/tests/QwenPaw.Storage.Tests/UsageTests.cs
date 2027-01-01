using QwenPaw.Core;
using Xunit;

namespace QwenPaw.Storage.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-usage-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private static readonly DateTimeOffset Start = new(2031, 4, 30, 23, 45, 0, TimeSpan.Zero);

    public UsageTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("primary", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "small"));
        _store.SaveAgent(new("main", "Paw", "Help", "primary"));
        _store.SaveChat(_chat);
    }

    private RunInfo Run(string id = "run", string? chatId = null, RunState state = RunState.Completed) =>
        new(id, chatId ?? _chat.Id, "fallback", "large", state, Start, Start.AddHours(1));

    private static UsageSlice[] Mixed() =>
    [
        new("primary", "small", "chat", new(100, 7, 10), Start),
        new("primary", "small", "chat", new(3), Start.AddMinutes(2)),
        new("fallback", "large", "chat", new(9, 9), Start.AddMinutes(20)),
        new("secondary", "compact", "scroll", new(20, 1, 1), Start.AddMinutes(30)),
        new("secondary", "compact", "chat", new(2), Start.AddMinutes(35))
    ];

    [Fact]
    public void FallbackAndSeparateScrollModelsRetainEveryTokenWithoutDoubleCharging()
    {
        var run = Run() with { UsageSlices = Mixed() };
        _store.SaveRun(run);
        Assert.Equal(new TokenUsage(134, 17, 11), _store.GetRun(run.Id)?.Usage);
        Assert.Equal(
        [
            new UsageSummary("fallback", "large", 1, 9, 9, 0),
            new UsageSummary("primary", "small", 1, 103, 7, 10),
            new UsageSummary("secondary", "compact", 1, 22, 1, 1)
        ], _store.Usage());
        var report = _store.UsageReport();
        Assert.Equal(1, report.Runs);
        Assert.Equal(134, report.InputTokens);
        Assert.Equal(17, report.OutputTokens);
        Assert.Equal(11, report.CachedTokens);
        Assert.Equal(151, report.TotalTokens);
        Assert.Equal(4, report.Rows.Count);
        Assert.Equal(new UsageRow("secondary", "compact", "scroll", 1, 20, 1, 1),
            Assert.Single(report.Rows, r => r.Purpose == "scroll"));
        Assert.Equal(151, report.Rows.Sum(r => r.TotalTokens));
        Assert.Equal(151, report.Daily.Sum(r => r.TotalTokens));
    }

    [Fact]
    public void PartialSnapshotsReplacePriorCountersAndFrozenRecordsRemainIdempotent()
    {
        var running = Run(state: RunState.Running) with { EndedAt = null, UsageSlices = Mixed()[..1] };
        _store.SaveRun(running);
        Assert.Equal(100, _store.UsageReport().InputTokens);
        _store.SaveRun(running with { State = RunState.WaitingForApproval, UsageSlices = Mixed()[..2] });
        Assert.Equal(103, Assert.Single(_store.Usage()).InputTokens);
        var finished = Run() with { UsageSlices = Mixed(), Usage = new(134, 17, 11) };
        _store.SaveRun(finished);
        _store.SaveRun(finished with { UsageSlices = Mixed() });
        using var opened = new PawStore(_root.FullName);
        var durable = Assert.Single(opened.Runs());
        Assert.Equal(finished, durable);
        Assert.Equal(finished.GetHashCode(), durable.GetHashCode());
        Assert.Equal(1, opened.UsageReport().Runs);
        Assert.Throws<InvalidOperationException>(() => opened.SaveRun(finished with
        {
            UsageSlices = [new("primary", "small", "chat", new(134, 17, 11))]
        }));
        Assert.Equal(4, opened.UsageReport().Rows.Count);
    }

    [Fact]
    public void InterruptingASlicedRunWithoutCountersPreservesItsAttribution()
    {
        var running = Run(state: RunState.Running) with { EndedAt = null, UsageSlices = Mixed() };
        _store.SaveRun(running);
        Assert.Throws<InvalidOperationException>(() =>
            _store.SaveRun(Run(state: RunState.Interrupted) with { Usage = new(999) }));
        _store.SaveRun(Run(state: RunState.Interrupted));
        var interrupted = Assert.Single(_store.Runs());
        Assert.Equal(RunState.Interrupted, interrupted.State);
        Assert.Equal(Mixed(), interrupted.UsageSlices);
        Assert.Equal(151, _store.UsageReport().TotalTokens);
    }

    [Fact]
    public void CallerOwnedArraysCannotMutateUsageSnapshots()
    {
        var input = Mixed();
        var run = Run() with { UsageSlices = input };
        input[0] = new("other", "other", "chat", new(500));
        run.UsageSlices![1] = input[0];
        _store.SaveRun(run);
        Assert.Equal(Mixed(), _store.GetRun(run.Id)?.UsageSlices);
    }

    [Fact]
    public void LegacyRunsRemainVisibleEvenWhenUsageWasNotReported()
    {
        _store.SaveRun(Run("legacy", state: RunState.Failed) with { Usage = new(5, 1, 3) });
        _store.SaveRun(Run("missing", state: RunState.Cancelled));
        _store.SaveRun(Run("empty") with { UsageSlices = [], Usage = new(1, 2) });
        Assert.All(_store.Runs(), r => Assert.Null(r.UsageSlices));
        Assert.Equal(new UsageSummary("fallback", "large", 3, 6, 3, 3), Assert.Single(_store.Usage()));
        var report = _store.UsageReport();
        Assert.Equal(new UsageRow("fallback", "large", "chat", 3, 6, 3, 3), Assert.Single(report.Rows));
        Assert.Equal(new DailyUsageRow(new(2031, 4, 30), "fallback", "large", "chat", 3, 6, 3, 3),
            Assert.Single(report.Daily));
        Assert.Equal(9, report.TotalTokens);
    }

    [Fact]
    public void DateBoundsAreInclusiveByChargeTimeAndCalendarZone()
    {
        var april = new DateOnly(2031, 4, 30);
        var may = new DateOnly(2031, 5, 1);
        _store.SaveRun(Run() with { UsageSlices = Mixed() });
        var before = _store.UsageReport(new(From: april, To: april));
        Assert.Equal(110, before.TotalTokens);
        Assert.Equal(1, before.Runs);
        Assert.Equal(april, Assert.Single(before.Daily).Date);
        var after = _store.UsageReport(new(From: may));
        Assert.Equal(41, after.TotalTokens);
        Assert.Equal(1, after.Runs);
        Assert.All(after.Daily, r => Assert.Equal(may, r.Date));
        var offset = TimeZoneInfo.CreateCustomTimeZone("Test/West", TimeSpan.FromHours(-5), "West", "West");
        Assert.Equal(151, _store.UsageReport(new(To: april, TimeZone: offset)).TotalTokens);
        Assert.Empty(_store.UsageReport(new(From: may, TimeZone: offset)).Rows);
        Assert.Equal(1, _store.UsageReport(new(From: april, To: may)).Runs);
        Assert.Throws<ArgumentException>(() => _store.UsageReport(new(From: may, To: april)));
    }

    [Fact]
    public async Task UsageSnapshotIsCancellableAndMatchesTheSynchronousProjection()
    {
        _store.SaveRun(Run() with { UsageSlices = Mixed() });
        var filter = new UsageFilter("main", TimeZone: TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"));
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.UsageReportAsync(filter, source.Token));
        var snapshot = await _store.UsageReportAsync(filter, TestContext.Current.CancellationToken);
        var expected = _store.UsageReport(filter);
        Assert.Equal(expected.TotalTokens, snapshot.TotalTokens);
        Assert.Equal(expected.Runs, snapshot.Runs);
        Assert.Equal(expected.Rows, snapshot.Rows);
        Assert.Equal(expected.Daily, snapshot.Daily);
        Assert.All(snapshot.Daily, row => Assert.Equal(new DateOnly(2031, 5, 1), row.Date));
    }

    [Fact]
    public void DistinctRunCountsAreIndependentForEachDayModelAndPurpose()
    {
        _store.SaveRun(Run() with
        {
            UsageSlices =
            [
                new("primary", "small", "chat", new(3)),
                new("primary", "small", "chat", new(4), Start.AddDays(1)),
                new("primary", "small", "chat", new(5), Start.AddDays(1)),
                new("primary", "small", "scroll", new(1))
            ]
        });
        _store.SaveRun(Run("second") with { UsageSlices = [new("primary", "small", "chat", new(4))] });
        Assert.Equal(new UsageSummary("primary", "small", 2, 17, 0, 0), Assert.Single(_store.Usage()));
        var chat = _store.UsageReport(new(Purpose: "chat"));
        Assert.Equal(2, chat.Runs);
        Assert.Equal(new UsageRow("primary", "small", "chat", 2, 16, 0, 0), Assert.Single(chat.Rows));
        Assert.Equal(
        [
            new DailyUsageRow(new(2031, 4, 30), "primary", "small", "chat", 2, 7, 0, 0),
            new DailyUsageRow(new(2031, 5, 1), "primary", "small", "chat", 1, 9, 0, 0)
        ], chat.Daily);
    }

    [Fact]
    public void AgentChatAndModelFiltersIntersectAndDeletionCascades()
    {
        _store.SaveAgent(new("other", "Other", "Help", "primary"));
        var another = ChatSpec.Create("other", sessionId: _chat.SessionId);
        _store.SaveChat(another);
        var sibling = ChatSpec.Create("main");
        _store.SaveChat(sibling);
        _store.SaveRun(Run() with { UsageSlices = Mixed() });
        _store.SaveRun(Run("second", another.Id) with { Usage = new(42) });
        _store.SaveRun(Run("third", sibling.Id) with { Usage = new(2) });
        _store.SaveChat(_chat with { Archived = true });
        Assert.Equal(195, _store.UsageReport().TotalTokens);
        Assert.Equal(153, _store.UsageReport(new(AgentId: "main")).TotalTokens);
        Assert.Equal(42, Assert.Single(_store.Usage("other")).InputTokens);
        Assert.Equal(21, _store.UsageReport(new("main", _chat.Id, ProviderId: "secondary",
            Model: "compact", Purpose: "scroll")).TotalTokens);
        Assert.Empty(_store.UsageReport(new("other", _chat.Id)).Rows);
        Assert.Empty(_store.UsageReport(new(ProviderId: "primary", Model: "large")).Rows);
        Assert.Empty(_store.UsageReport(new(Purpose: "' OR 1 = 1 --")).Rows);
        _store.DeleteChat(_chat.Id);
        Assert.Equal(44, _store.UsageReport().TotalTokens);
    }

    [Fact]
    public void InvalidUsageCannotOverwriteAValidCheckpoint()
    {
        var current = Run(state: RunState.Running) with { UsageSlices = Mixed()[..1] };
        _store.SaveRun(current);
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.SaveRun(Run() with
        {
            UsageSlices = [new("p", "m", "chat", new(1, 2, -1))]
        }));
        Assert.Throws<ArgumentException>(() => _store.SaveRun(Run() with { Usage = new(999), UsageSlices = Mixed() }));
        Assert.Throws<ArgumentException>(() => _store.SaveRun(Run() with { UsageSlices = [null!] }));
        Assert.Throws<ArgumentException>(() => _store.SaveRun(Run() with
        {
            UsageSlices = [new("p", "m", " ", new(1))]
        }));
        Assert.Throws<OverflowException>(() => _store.SaveRun(Run() with
        {
            UsageSlices = [new("p", "m", "chat", new(int.MaxValue)), new("p", "m", "chat", new(1))]
        }));
        Assert.Equal(107, _store.UsageReport().TotalTokens);
        Assert.Equal(RunState.Running, Assert.Single(_store.Runs()).State);
    }

    [Fact]
    public void CrossRunTotalsUseLongCountersAndSurviveBackupAndRestore()
    {
        var backup = Path.Combine(_root.FullName, "usage.db");
        _store.SaveRun(Run("a") with { UsageSlices = [new("p", "m", "chat", new(int.MaxValue, 42))] });
        _store.SaveRun(Run("b") with { UsageSlices = [new("p", "m", "chat", new(int.MaxValue, 53))] });
        _store.Backup(backup);
        _store.DeleteChat(_chat.Id);
        Assert.Empty(_store.UsageReport().Daily);
        _store.Restore(backup);
        Assert.Equal(2L * int.MaxValue, Assert.Single(_store.Usage()).InputTokens);
        Assert.Equal(2L * int.MaxValue + 95, _store.UsageReport().TotalTokens);
        Assert.Equal(2, Assert.Single(_store.UsageReport().Daily).Runs);
    }

    [Fact]
    public void RepeatedLocalHourDuringDaylightSavingTransitionCountsBothCharges()
    {
        var twoAm = new DateTime(1, 1, 1, 2, 0, 0, DateTimeKind.Unspecified);
        var spring = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(twoAm, 3, 2, DayOfWeek.Sunday);
        var fall = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(twoAm, 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1),
            new DateTime(2040, 12, 31), TimeSpan.FromHours(1), spring, fall);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test/Seasonal", TimeSpan.FromHours(-5), "Seasonal",
            "Standard", "Daylight", [rule]);
        var first = new DateTimeOffset(2031, 11, 2, 1, 30, 0, TimeSpan.FromHours(-4));
        var second = first.ToOffset(TimeSpan.FromHours(-5)).AddHours(1);
        _store.SaveRun(Run() with
        {
            StartedAt = first.AddHours(-2),
            EndedAt = second.AddHours(1),
            UsageSlices =
            [
                new("p", "m", "chat", new(1), first.AddHours(-2)),
                new("p", "m", "chat", new(2), first),
                new("p", "m", "chat", new(3), second)
            ]
        });
        var day = new DateOnly(2031, 11, 2);
        var report = _store.UsageReport(new(From: day, To: day, TimeZone: zone));
        Assert.Equal(5, report.TotalTokens);
        Assert.Equal(1, Assert.Single(report.Daily).Runs);
        Assert.Equal(6, _store.UsageReport(new(From: day, To: day)).TotalTokens);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
