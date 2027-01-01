using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.CloudPlans.Tests;

public sealed partial class CloudPlanTests
{
    [Theory]
    [InlineData("scheduled", "local", "console")]
    [InlineData("mission-import", "local", "console")]
    [InlineData("chat", "another-user", "console")]
    [InlineData("chat", "local", "telegram")]
    [InlineData("chat", "remote", "webhook")]
    public void SyntheticAndChannelSessionsCannotSeeOrEditLocalPlans(string source, string user, string channel)
    {
        CreatePlan();
        var other = ChatSpec.Create("main", source: source, userId: user, channel: channel);
        _store.SaveChat(other);
        Assert.Throws<UnauthorizedAccessException>(() => _plans.History(other.Id));
        Assert.Throws<UnauthorizedAccessException>(() => _plans.Load(other.Id));
        Assert.Throws<UnauthorizedAccessException>(() => _plans.ManagePrd(other.Id, 0, Create(), Token));
        Assert.Throws<UnauthorizedAccessException>(() => _plans.Compare(other.Id, 0, Table, cancellationToken: Token));
        Assert.Null(_store.Setting("cloud-plan:" + other.Id));
        Assert.Single(_plans.History(_chat.Id));
    }

    [Fact]
    public void ArchivingMakesTheJournalReadOnlyAndDeletionDeniesAccess()
    {
        var created = CreatePlan();
        _store.SaveChat(_chat with { Archived = true });
        Assert.Equal(created.Revision, _plans.Load(_chat.Id).Revision);
        Assert.Throws<InvalidOperationException>(() => _plans.Review(_chat.Id, created.Revision, cancellationToken: Token));
        _store.DeleteChat(_chat.Id);
        Assert.Throws<KeyNotFoundException>(() => _plans.Load(_chat.Id));
        Assert.Throws<KeyNotFoundException>(() => _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token));
    }

    [Fact]
    public void AJournalCannotBeCopiedToADifferentChatOrAgent()
    {
        CreatePlan();
        _store.SaveAgent(new("other", "Other", "", "fixture"));
        foreach (var agent in new[] { "main", "other" })
        {
            var other = ChatSpec.Create(agent);
            _store.SaveChat(other);
            Assert.Equal(0, _plans.Load(other.Id).Revision);
            _store.SetSetting("cloud-plan:" + other.Id, _store.Setting(Key));
            Assert.Throws<InvalidDataException>(() => _plans.Load(other.Id));
            Assert.Throws<InvalidDataException>(() => _plans.Review(other.Id, 1, cancellationToken: Token));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"schema":1,"schema":1}""")]
    [InlineData("""{"schema":2,"snapshots":[]}""")]
    [InlineData("not JSON")]
    public void CorruptSavedDataIsNeverSilentlyReplaced(string raw)
    {
        _store.SetSetting(Key, raw);
        Assert.Throws<InvalidDataException>(() => _plans.Load(_chat.Id));
        Assert.Throws<InvalidDataException>(() => CreatePlan());
        Assert.Equal(raw, _store.Setting(Key));
    }

    [Fact]
    public void HistoryRetainsTheNewestRevisionsAndNeverSubstitutesForAnExpiredVersion()
    {
        CloudPlan current = new();
        for (int i = 0; i < CloudPlanService.MaxSnapshots + 3; i++)
            current = _plans.Compare(_chat.Id, current.Revision, Table, cancellationToken: Token);
        var revisions = _plans.History(_chat.Id).Select(x => x.Revision).ToArray();
        Assert.Equal(CloudPlanService.MaxSnapshots, revisions.Length);
        Assert.Equal(current.Revision, revisions[0]);
        Assert.Equal(4, revisions[^1]);
        Assert.Throws<KeyNotFoundException>(() => _plans.Load(_chat.Id, 3));
        Assert.Equal(4, _plans.Load(_chat.Id, 4).Revision);
    }

    [Fact]
    public void ByteLimitsBoundRetainedHistoryAndRejectAnOversizeEditWithoutEviction()
    {
        string payload = new('x', 500);
        var data = JsonSerializer.Serialize(Enumerable.Repeat(Enumerable.Repeat(payload, 10).ToArray(), 25));
        CloudPlan current = new();
        for (int i = 0; i < 10; i++)
            current = _plans.Compare(_chat.Id, current.Revision, data, cancellationToken: Token);
        string previous = _store.Setting(Key)!;
        Assert.True(Encoding.UTF8.GetByteCount(previous) <= 1024 * 1024);
        Assert.InRange(_plans.History(_chat.Id).Count, 2, 9);
        var stories = Enumerable.Range(1, 24).Select(i => new
        {
            id = $"US-{i:000}",
            title = "Story",
            description = new string('z', 3900),
            priority = 1,
            acceptanceCriteria = new[] { "Verify" }
        });
        Assert.Throws<ArgumentException>(() => Edit(current, new { operation = "create", project = "p", description = "d", stories }));
        Assert.Throws<ArgumentException>(() =>
            _plans.Compare(_chat.Id, current.Revision, new string('z', 192 * 1024 + 1), cancellationToken: Token));
        Assert.Equal(previous, _store.Setting(Key));
    }

    private sealed class ConcurrentClock(Barrier gate, DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            // Both services have read the same raw SQLite value when they reach this point.
            if (!gate.SignalAndWait(TimeSpan.FromSeconds(20), Token)) throw new TimeoutException();
            return now;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactlyOneConcurrentWriterCanCommitTheReviewedRevision(bool deciding)
    {
        var first = deciding ? _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token) : new CloudPlan();
        using var second = new PawStore(_root.FullName);
        using var gate = new Barrier(2);
        var time = new ConcurrentClock(gate, _clock.Now);
        var left = new CloudPlanService(_store, time);
        var right = new CloudPlanService(second, time);

        CloudPlan? Attempt(CloudPlanService service, bool choose)
        {
            try
            {
                if (!deciding) return service.Compare(_chat.Id, 0, Table, cancellationToken: Token);
                return choose
                    ? service.Choose(_chat.Id, first.Revision, first.Comparison!.Id, 1, cancellationToken: Token)
                    : service.Decline(_chat.Id, first.Revision, first.Comparison!.Id, cancellationToken: Token);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("plan changed", StringComparison.Ordinal))
            {
                return null;
            }
        }

        var attempts = await Task.WhenAll(Task.Run(() => Attempt(left, true), Token),
            Task.Run(() => Attempt(right, false), Token));
        var committed = Assert.Single(attempts.OfType<CloudPlan>());
        var saved = _plans.Load(_chat.Id);
        Assert.Equal(committed.Comparison!.Id, saved.Comparison!.Id);
        Assert.Equal(committed.Comparison.Status, saved.Comparison.Status);
        Assert.Equal(first.Revision + 1, saved.Revision);
        Assert.Equal(deciding ? 2 : 1, _plans.History(_chat.Id).Count);
    }

    [Fact]
    public void DamagedDraftCannotBecomeARecordedPassWithoutAnyOwnerReview()
    {
        CreatePlan();
        var journal = System.Text.Json.Nodes.JsonNode.Parse(_store.Setting(Key)!)!;
        journal["snapshots"]![0]!["prd"]!["userStories"]![0]!["passes"] = true;
        _store.SetSetting(Key, journal.ToJsonString());
        Assert.Throws<InvalidDataException>(() => _plans.Load(_chat.Id));
    }

    [Fact]
    public void AComparisonSnapshotCannotPretendToContainAnOwnerChoice()
    {
        _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token);
        var journal = System.Text.Json.Nodes.JsonNode.Parse(_store.Setting(Key)!)!;
        var table = journal["snapshots"]![0]!["comparison"]!;
        table["status"] = "Selected";
        table["choice"] = new System.Text.Json.Nodes.JsonObject
        {
            ["proposalNumber"] = 1,
            ["notes"] = null,
            ["decidedAt"] = _clock.Now
        };
        _store.SetSetting(Key, journal.ToJsonString());
        Assert.Throws<InvalidDataException>(() => _plans.Load(_chat.Id));
    }

    [Fact]
    public void OptionalOwnerNotesCanBeLeftEmptyWhileChangeRequestsRequireFeedback()
    {
        var created = CreatePlan();
        var review = _plans.Review(_chat.Id, created.Revision, "", Token);
        Assert.Null(review.Review!.Notes);
        var pending = _plans.Compare(_chat.Id, review.Revision, Table, cancellationToken: Token);
        var decided = _plans.Choose(_chat.Id, pending.Revision, pending.Comparison!.Id, 1, " ", Token);
        Assert.Null(decided.Comparison!.Choice!.Notes);
    }
}
