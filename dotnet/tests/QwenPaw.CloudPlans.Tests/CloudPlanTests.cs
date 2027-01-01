using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.CloudPlans.Tests;

public sealed partial class CloudPlanTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-cloudplans-");
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private readonly PawStore _store;
    private readonly Clock _clock = new();
    private readonly CloudPlanService _plans;
    private string Key => "cloud-plan:" + _chat.Id;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public CloudPlanTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("fixture", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "synthetic"));
        _store.SaveAgent(new("main", "Owner", "", "fixture"));
        _store.SaveChat(_chat);
        _plans = new(_store, _clock);
    }

    private static string[] Row(string type = "ECS", string cost = "¥960") =>
        [type, "Web server", "2 cores", "Region A", "1", "monthly", "1 year", "¥1200", "20%", cost];

    private static string[] Total(string text = "Total", string amount = "≈¥1060/month") =>
        [text, "", "", "", "", "", "", "", "", amount];

    private static string Table => JsonSerializer.Serialize(new[] { Row(), Total() });

    private static object Story(int id) => new
    {
        id = $"US-{id:000}",
        title = $"Story {id}",
        description = "Private ownership",
        acceptanceCriteria = new[] { "Owner can inspect the configuration." },
        priority = id
    };

    private static string Create(int count = 2) => JsonSerializer.Serialize(new
    {
        operation = "create",
        project = "PrivateCloud Example",
        description = "Plan only",
        stories = Enumerable.Range(1, count).Select(Story).ToArray()
    });

    private CloudPlan CreatePlan() => _plans.ManagePrd(_chat.Id, 0, Create(), Token);

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    [Fact]
    public void EmptyReadsDoNotCreateAnySettings()
    {
        var empty = _plans.Load(_chat.Id);
        Assert.Equal(0, empty.Revision);
        Assert.Null(empty.Comparison);
        Assert.Null(empty.Prd);
        Assert.False(empty.IsReviewed);
        Assert.False(empty.AllDone);
        Assert.Empty(_plans.History(_chat.Id));
        Assert.Null(_store.Setting(Key));
    }

    [Fact]
    public void ChangesSurviveReopeningAndReturnedObjectsAreDetached()
    {
        var created = CreatePlan();
        var reviewed = _plans.Review(_chat.Id, created.Revision, "Owner reviewed the draft.", cancellationToken: Token);
        var progress = _plans.MarkPassed(_chat.Id, reviewed.Revision, ["US-001"], cancellationToken: Token);
        Assert.True(progress.IsReviewed);
        Assert.Equal(created.Revision, progress.ReviewedRevision);
        Assert.Equal(1, progress.Passed);
        Assert.Equal(2, progress.Total);
        Assert.False(progress.AllDone);
        progress.Prd!.UserStories[0].AcceptanceCriteria[0] = "changed outside storage";
        using var other = new PawStore(_root.FullName);
        var reopened = new CloudPlanService(other, _clock);
        var loaded = reopened.Load(_chat.Id);
        Assert.Equal(progress.Revision, loaded.Revision);
        Assert.True(loaded.IsReviewed);
        Assert.Equal("Owner reviewed the draft.", loaded.Review?.Notes);
        Assert.Equal("Owner can inspect the configuration.", loaded.Prd!.UserStories[0].AcceptanceCriteria[0]);
        Assert.True(loaded.Prd.UserStories[0].Passes);
        Assert.False(reopened.Load(_chat.Id, created.Revision).IsReviewed);
        Assert.Equal(["mark_passed", "review", "create"], reopened.History(_chat.Id).Select(x => x.Operation));
    }
}
