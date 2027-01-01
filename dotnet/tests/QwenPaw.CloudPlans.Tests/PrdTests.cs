using System.Text.Json;

namespace QwenPaw.CloudPlans.Tests;

public sealed partial class CloudPlanTests
{
    private CloudPlan Edit(CloudPlan plan, object args) =>
        _plans.ManagePrd(_chat.Id, plan.Revision, JsonSerializer.Serialize(args), Token);

    [Fact]
    public void CreatePreservesOrderAndSupportsEncodedStoriesAndNotes()
    {
        const string stories = """
            [{"id":"US-002","title":"Later","description":"Second","acceptanceCriteria":["A"],"priority":2},
             {"id":"US-001","title":"First","description":"First","acceptanceCriteria":["B"],"priority":1,"notes":"Owner"}]
            """;
        var created = Edit(new(), new { operation = "create", project = "PrivateCloud Demo", description = "Plan", stories });
        Assert.Equal(created.Revision, created.PrdRevision);
        Assert.False(created.IsReviewed);
        var document = Assert.IsType<PrdDocument>(created.Prd);
        Assert.Equal("mission/private-cloud-demo", document.BranchName);
        Assert.Equal(["US-002", "US-001"], document.UserStories.Select(s => s.Id));
        Assert.All(document.UserStories, s => Assert.False(s.Passes));
        Assert.Equal("Owner", document.UserStories[1].Notes);
        Assert.Throws<InvalidOperationException>(() => _plans.ManagePrd(_chat.Id, created.Revision, Create(), Token));
        Assert.Throws<InvalidOperationException>(() => _plans.MarkPassed(_chat.Id, created.Revision, ["US-001"], Token));
        Assert.Single(_plans.History(_chat.Id));
    }

    [Fact]
    public void EditsResetChangedStoriesAndRequireReviewOfTheNewRevision()
    {
        var created = CreatePlan();
        var reviewed = _plans.Review(_chat.Id, created.Revision, cancellationToken: Token);
        var passed = _plans.MarkPassed(_chat.Id, reviewed.Revision, ["US-001", "US-002"], Token);
        Assert.True(passed.AllDone);
        var updated = Edit(passed, new
        {
            operation = "update",
            story_id = "US-002",
            fields = """{"title":"Updated","description":"New plan","acceptanceCriteria":["Check this"],"priority":1,"notes":"Changed"}"""
        });
        Assert.Equal(1, updated.Passed);
        Assert.False(updated.IsReviewed);
        Assert.Equal(created.Revision, updated.ReviewedRevision);
        Assert.Equal(updated.Revision, updated.PrdRevision);
        var story = updated.Prd!.UserStories[1];
        Assert.Equal("Updated", story.Title);
        Assert.Equal("New plan", story.Description);
        Assert.Equal("Check this", Assert.Single(story.AcceptanceCriteria));
        Assert.Equal(1, story.Priority);
        Assert.Equal("Changed", story.Notes);
        Assert.False(story.Passes);
        Assert.Throws<InvalidOperationException>(() => _plans.MarkPassed(_chat.Id, updated.Revision, ["US-002"], Token));
        Assert.Throws<InvalidOperationException>(() => _plans.Review(_chat.Id, passed.Revision, cancellationToken: Token));
        var again = _plans.Review(_chat.Id, updated.Revision, cancellationToken: Token);
        var completed = _plans.MarkPassed(_chat.Id, again.Revision, ["US-002"], Token);
        Assert.True(completed.AllDone);
        Assert.Equal(updated.Revision, completed.ReviewedRevision);
        Assert.True(_plans.Load(_chat.Id, passed.Revision).AllDone);
        Assert.Equal("Story 2", _plans.Load(_chat.Id, passed.Revision).Prd!.UserStories[1].Title);
    }

    [Fact]
    public void DuplicateIdsAndMixedTargetListsCannotPartiallyApply()
    {
        var plan = CreatePlan();
        var reviewed = _plans.Review(_chat.Id, plan.Revision, cancellationToken: Token);
        string[] mixed = ["US-001", "US-999"];
        Assert.Throws<ArgumentException>(() => Edit(reviewed, new { operation = "add", story = Story(1) }));
        Assert.Throws<ArgumentException>(() => Edit(reviewed, new { operation = "delete", story_ids = mixed }));
        Assert.Throws<ArgumentException>(() => _plans.MarkPassed(_chat.Id, reviewed.Revision, mixed, Token));
        Assert.Throws<ArgumentException>(() => _plans.MarkPassed(_chat.Id, reviewed.Revision, ["US-001", "US-001"], Token));
        Assert.Throws<ArgumentException>(() => _plans.MarkPassed(_chat.Id, reviewed.Revision, [], Token));
        var unchanged = _plans.Load(_chat.Id);
        Assert.Equal(reviewed.Revision, unchanged.Revision);
        Assert.Equal(2, unchanged.Total);
        Assert.Equal(0, unchanged.Passed);
        Assert.True(unchanged.IsReviewed);
    }

    [Fact]
    public void EmptyDraftCanBeRebuiltAndCannotBeReviewedOrReportedComplete()
    {
        var created = CreatePlan();
        var emptied = Edit(created, new { operation = "delete", story_ids = new[] { "US-001", "US-002" } });
        Assert.Equal(0, emptied.Total);
        Assert.False(emptied.AllDone);
        Assert.Throws<InvalidOperationException>(() => _plans.Review(_chat.Id, emptied.Revision, cancellationToken: Token));
        var added = Edit(emptied, new { operation = "add", story = JsonSerializer.Serialize(Story(3)) });
        Assert.Equal("US-003", Assert.Single(added.Prd!.UserStories).Id);
        Assert.Equal(1, _plans.Load(_chat.Id).Total);
    }

    [Fact]
    public void ProposalAndPrdReviewsHaveIndependentMeaning()
    {
        var draft = CreatePlan();
        var pending = _plans.Compare(_chat.Id, draft.Revision, Table, cancellationToken: Token);
        var selected = _plans.Choose(_chat.Id, pending.Revision, pending.Comparison!.Id, 1, cancellationToken: Token);
        Assert.False(selected.IsReviewed);
        var reviewed = _plans.Review(_chat.Id, selected.Revision, cancellationToken: Token);
        Assert.Equal(draft.PrdRevision, reviewed.ReviewedRevision);
        Assert.Equal(ProposalStatus.Selected, reviewed.Comparison!.Status);
        var fresh = _plans.Compare(_chat.Id, reviewed.Revision, Table, cancellationToken: Token);
        Assert.True(fresh.IsReviewed);
        Assert.Equal(ProposalStatus.Pending, fresh.Comparison!.Status);
        Assert.Null(fresh.Comparison.Choice);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"id":"US-099"}""")]
    [InlineData("""{"passes":true}""")]
    [InlineData("""{"passes":false}""")]
    [InlineData("""{"title":" "}""")]
    [InlineData("""{"description":false}""")]
    [InlineData("""{"priority":false}""")]
    [InlineData("""{"priority":0}""")]
    [InlineData("""{"priority":-1}""")]
    [InlineData("""{"priority":1.5}""")]
    [InlineData("""{"priority":"1"}""")]
    [InlineData("""{"priority":2147483648}""")]
    [InlineData("""{"title":"Story 1"}""")]
    [InlineData("""{"notes":"\u001b[31m"}""")]
    [InlineData("""{"notes":"\u202eoverridden"}""")]
    [InlineData("""{"unknown":true}""")]
    [InlineData("""{"acceptanceCriteria":[]}""")]
    [InlineData("""{"acceptanceCriteria":"single"}""")]
    [InlineData("""{"acceptanceCriteria":[false]}""")]
    [InlineData("""{"acceptanceCriteria":["", "ok"]}""")]
    [InlineData("""{"acceptanceCriteria":[null]}""")]
    [InlineData("""{"title":"first","title":"second"}""")]
    [InlineData("""{"state":"execution_confirmed"}""")]
    public void InvalidPatchesDoNotWriteARevision(string fields)
    {
        var draft = CreatePlan();
        var before = _store.Setting(Key);
        Assert.Throws<ArgumentException>(() => Edit(draft, new { operation = "update", story_id = "US-001", fields }));
        Assert.Equal(before, _store.Setting(Key));
    }

    [Theory]
    [InlineData("US-000")]
    [InlineData("S1")]
    [InlineData("US-1")]
    [InlineData("US-1234")]
    [InlineData("US-٠٠١")]
    [InlineData("US-0/1")]
    public void StoryIdentifiersAreCanonical(string id)
    {
        var draft = CreatePlan();
        var story = new { id, title = "title", description = "body", acceptanceCriteria = new[] { "criterion" }, priority = 1 };
        Assert.Throws<ArgumentException>(() => Edit(draft, new { operation = "add", story }));
    }

    [Theory]
    [InlineData("other/path")]
    [InlineData("mission/../../outside")]
    [InlineData("mission/-")]
    [InlineData("mission/Title")]
    [InlineData("mission/a b")]
    [InlineData("mission/a;run")]
    public void BranchNamesAreOnlyMissionLabels(string branch)
    {
        var args = new { operation = "create", project = "p", description = "d", branch_name = branch, stories = new[] { Story(1) } };
        Assert.Throws<ArgumentException>(() => Edit(new(), args));
        Assert.Null(_store.Setting(Key));
    }

    [Fact]
    public void DraftLimitsAndRequiredFieldsAreCheckedAtomically()
    {
        Assert.Throws<ArgumentException>(() => _plans.ManagePrd(_chat.Id, 0, Create(65), Token));
        Assert.Throws<ArgumentException>(() => _plans.ManagePrd(_chat.Id, 0, Create(0), Token));
        Assert.Throws<ArgumentException>(() => Edit(new(), new
        {
            operation = "create",
            project = "p",
            description = "d",
            stories = new[] { Story(1), Story(1) }
        }));
        Assert.Throws<ArgumentException>(() => Edit(new(), new { operation = "create", project = "p", description = "d" }));
        Assert.Null(_store.Setting(Key));
        var full = _plans.ManagePrd(_chat.Id, 0, Create(64), Token);
        Assert.Equal(64, full.Total);
        Assert.Throws<ArgumentException>(() => Edit(full, new { operation = "add", story = Story(65) }));
        Assert.Throws<ArgumentException>(() => Edit(full, new
        {
            operation = "update",
            story_id = "US-001",
            fields = new { acceptanceCriteria = Enumerable.Repeat("x", 25) }
        }));
        Assert.Single(_plans.History(_chat.Id));
    }
}
