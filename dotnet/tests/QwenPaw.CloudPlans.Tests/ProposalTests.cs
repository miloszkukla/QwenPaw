using System.Text.Json;

namespace QwenPaw.CloudPlans.Tests;

public sealed partial class CloudPlanTests
{
    [Fact]
    public void FlatTablesStripHeadersAndSplitOnLocalizedTotalsWithoutRepricing()
    {
        string[] header = ["资源类型", "资源用途", "规格", "地域", "数量", "计费方式", "时长", "原价", "优惠", "预估算费用"];
        var rows = new[] { header, Row(), Total("合计"), header, Row("RDS"), Total("总计", "unknown") };
        var snapshot = _plans.Compare(_chat.Id, 0, JsonSerializer.Serialize(rows), """["Lean","Managed"]""", cancellationToken: Token);
        var comparison = Assert.IsType<ProposalComparison>(snapshot.Comparison);
        Assert.Equal(header, comparison.Headers);
        Assert.Equal(["Lean", "Managed"], comparison.Proposals.Select(p => p.Name));
        Assert.Equal(["≈¥1060/month", "unknown"], comparison.Proposals.Select(p => p.EstimatedCost));
        Assert.All(comparison.Proposals, p =>
        {
            Assert.Equal(2, p.Rows.Length);
            Assert.False(p.Rows[0].IsTotal);
            Assert.True(p.Rows[1].IsTotal);
            Assert.Equal(10, p.Rows[0].Cells.Length);
        });
        Assert.Equal(ProposalStatus.Pending, comparison.Status);
        Assert.Null(comparison.Choice);
        Assert.Equal(TimeSpan.FromHours(1), comparison.ExpiresAt - comparison.CreatedAt);
        Assert.Equal("RDS", _plans.Load(_chat.Id).Comparison!.Proposals[1].Rows[0].Cells[0].Text);
    }

    [Fact]
    public void NestedTablesPreserveReferencesAndDoNotInventTotals()
    {
        object[] cells = Row().Cast<object>().ToArray();
        cells[0] = new { text = "ECS", url = "https://example.invalid/reference" };
        var nested = JsonSerializer.Serialize(new[] { new[] { cells }, new[] { Row("OSS").Cast<object>().ToArray() } });
        var result = _plans.Compare(_chat.Id, 0, nested, cancellationToken: Token).Comparison!;
        Assert.Equal(["方案一", "方案二"], result.Proposals.Select(p => p.Name));
        Assert.Equal(new("ECS", "https://example.invalid/reference"), result.Proposals[0].Rows[0].Cells[0]);
        Assert.All(result.Proposals, p => Assert.Null(p.EstimatedCost));
    }

    [Fact]
    public void StrategyNamesCanGroupRowsWithoutTotals()
    {
        var data = JsonSerializer.Serialize(new[] { Row("A"), Row("B"), Row("C"), Row("D") });
        var result = _plans.Compare(_chat.Id, 0, data, """["One","Two"]""", cancellationToken: Token).Comparison!;
        Assert.Equal(2, result.Proposals.Length);
        Assert.Equal(["C", "D"], result.Proposals[1].Rows.Select(r => r.Cells[0].Text));
    }

    [Fact]
    public void OwnerChoiceIsBoundToOneComparisonAndRevision()
    {
        var first = _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token);
        var second = _plans.Compare(_chat.Id, first.Revision, Table, cancellationToken: Token);
        string oldId = first.Comparison!.Id, current = second.Comparison!.Id;
        Assert.NotEqual(oldId, current);
        Assert.Throws<InvalidOperationException>(() => _plans.Choose(_chat.Id, first.Revision, oldId, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => _plans.Choose(_chat.Id, second.Revision, oldId, 1, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _plans.Choose(_chat.Id, second.Revision, current, 0, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _plans.Choose(_chat.Id, second.Revision, current, 2, cancellationToken: Token));
        var selected = _plans.Choose(_chat.Id, second.Revision, current, 1, "For discussion", cancellationToken: Token);
        Assert.Equal(ProposalStatus.Selected, selected.Comparison!.Status);
        Assert.Equal(new ProposalChoice(1, "For discussion", _clock.Now), selected.Comparison.Choice);
        Assert.Throws<InvalidOperationException>(() => _plans.Decline(_chat.Id, selected.Revision, current, cancellationToken: Token));
        var next = _plans.Compare(_chat.Id, selected.Revision, Table, cancellationToken: Token);
        Assert.Null(next.Comparison!.Choice);
        Assert.Equal(ProposalStatus.Pending, next.Comparison.Status);
        Assert.Equal(ProposalStatus.Selected, _plans.Load(_chat.Id, selected.Revision).Comparison!.Status);
        Assert.Empty(_store.Runs());
        Assert.Empty(_store.History(_chat.Id));
    }

    [Fact]
    public void ExpiryNeverRecordsAnOwnerChoiceEvenAfterRestart()
    {
        var initial = _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token);
        _clock.Now = initial.Comparison!.ExpiresAt.AddTicks(-1);
        Assert.Equal(ProposalStatus.Pending, _plans.Load(_chat.Id).Comparison!.Status);
        _clock.Now = initial.Comparison.ExpiresAt;
        var restarted = new CloudPlanService(_store, _clock);
        var result = restarted.Load(_chat.Id);
        Assert.Equal(ProposalStatus.Expired, result.Comparison!.Status);
        Assert.Null(result.Comparison.Choice);
        Assert.Throws<InvalidOperationException>(() => restarted.Choose(_chat.Id, initial.Revision, initial.Comparison.Id, 1, cancellationToken: Token));
        Assert.Single(restarted.History(_chat.Id));
        var replacement = restarted.Compare(_chat.Id, initial.Revision, Table, cancellationToken: Token);
        Assert.Equal(ProposalStatus.Pending, replacement.Comparison!.Status);
        Assert.NotEqual(initial.Comparison.Id, replacement.Comparison.Id);
    }

    [Fact]
    public void FeedbackAndDecliningCloseWithoutSelectingOrReviewing()
    {
        var initial = _plans.Compare(_chat.Id, 0, Table, cancellationToken: Token);
        string id = initial.Comparison!.Id;
        Assert.Throws<ArgumentException>(() => _plans.RequestChanges(_chat.Id, initial.Revision, id, " ", cancellationToken: Token));
        var changes = _plans.RequestChanges(_chat.Id, initial.Revision, id, "Other region", cancellationToken: Token);
        Assert.Equal(ProposalStatus.ChangesRequested, changes.Comparison!.Status);
        Assert.Null(changes.Comparison.Choice!.ProposalNumber);
        Assert.Equal("Other region", changes.Comparison.Choice.Notes);
        var replacement = _plans.Compare(_chat.Id, changes.Revision, Table, cancellationToken: Token);
        var no = _plans.Decline(_chat.Id, replacement.Revision, replacement.Comparison!.Id, cancellationToken: Token);
        Assert.Equal(ProposalStatus.Declined, no.Comparison!.Status);
        Assert.Null(no.Comparison.Choice!.ProposalNumber);
        Assert.False(no.IsReviewed);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[[]]")]
    [InlineData("[[[]]]")]
    [InlineData("[[1,2,3,4,5,6,7,8,9,10]]")]
    [InlineData("""[["ECS","","","","","","","",""]]""")]
    [InlineData("""[["ECS","","","","","","","","","", ""]]""")]
    [InlineData("""[["ECS","","","","","","","","",{}]]""")]
    [InlineData("""[["ECS","","","","","","","","",{"text":"price","extra":true}]]""")]
    [InlineData("""[["ECS","","","","","","","","",{"text":"price","text":"other"}]]""")]
    [InlineData("""[["资源类型","","","","","","","","",""]]""")]
    [InlineData("""[["total","","","","","","","","",""]]""")]
    [InlineData("""[[["ECS","","","","","","","","",""],["bad"]]]""")]
    public void InvalidTablesAreRejectedWithoutSilentlyDroppingRows(string json)
    {
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, json, cancellationToken: Token));
        Assert.Null(_store.Setting(Key));
    }

    [Theory]
    [InlineData("file:///local")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:password@example.invalid/")]
    [InlineData("http://example.invalid/")]
    [InlineData("https://example.invalid/a b")]
    [InlineData("https://example.invalid/\\other")]
    public void UnsafeReferencesAreRejected(string url)
    {
        var cells = Row().Cast<object>().ToArray();
        cells[0] = new { text = "ECS", url };
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, JsonSerializer.Serialize(new[] { cells }), cancellationToken: Token));
        Assert.Empty(_plans.History(_chat.Id));
    }

    [Fact]
    public void TableAndLabelLimitsApplyBeforePersistence()
    {
        var tooMany = Enumerable.Range(1, 6).Select(_ => new[] { Row() });
        var tooLong = Enumerable.Range(1, 65).Select(_ => Row());
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, JsonSerializer.Serialize(tooMany), cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, JsonSerializer.Serialize(tooLong), cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, Table, """["one","two"]""", cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, Table, """[""]""", cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => _plans.Compare(_chat.Id, 0, Table, "[1]", cancellationToken: Token));
        Assert.Throws<ArgumentException>(() =>
            _plans.Compare(_chat.Id, 0, JsonSerializer.Serialize(new[] { Row(new string('x', 513)) }), cancellationToken: Token));
        Assert.Null(_store.Setting(Key));
    }
}
