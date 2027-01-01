using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.CloudPlans.Tests;

public sealed partial class CloudPlanTests
{
    [Fact]
    public void OnlyTheTwoDraftToolsAreExposedAndBothRequireHostApproval()
    {
        Assert.Equal(["proposal_choice", "manage_prd"], CloudPlanService.Tools.Select(t => t.Name));
        Assert.All(CloudPlanService.Tools, tool =>
        {
            Assert.True(tool.RequiresApproval);
            var schema = JsonElement.Parse(tool.Schema);
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.DoesNotContain("mark_passed", tool.Schema);
            Assert.DoesNotContain("loop_dir", tool.Schema);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DraftToolReceiptsRequireAnOwnerActionAndCannotBeReplayed(bool encoded)
    {
        object data = encoded ? Table : new[] { Row(), Total() };
        object strategy_names = encoded ? """["Starter"]""" : new[] { "Starter" };
        var compare = new ToolCall("choose", "proposal_choice", JsonSerializer.Serialize(new { data, strategy_names }));
        var receipt = await _plans.ExecuteDraftAsync(_chat.Id, 0, compare, Token);
        Assert.False(receipt.IsError, receipt.Text);
        Assert.Equal(Role.Tool, receipt.Role);
        Assert.Equal(compare.Name, receipt.ToolName);
        Assert.Equal(compare.Id, receipt.ToolCallId);
        Assert.DoesNotContain("Starter", receipt.Text);
        var result = JsonElement.Parse(receipt.Text);
        Assert.Equal("pending_owner_choice", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("stop").GetBoolean());
        Assert.Contains("UI or CLI", result.GetProperty("message").GetString());
        var plan = _plans.Load(_chat.Id);
        Assert.Equal(plan.Revision, result.GetProperty("revision").GetInt64());
        Assert.Equal(plan.Comparison!.Id, result.GetProperty("comparison_id").GetString());
        Assert.Null(plan.Comparison.Choice);
        Assert.True((await _plans.ExecuteDraftAsync(_chat.Id, 0, compare, Token)).IsError);
        var edit = new ToolCall("create", "manage_prd", Create());
        var pending = await _plans.ExecuteDraftAsync(_chat.Id, plan.Revision, edit, Token);
        Assert.False(pending.IsError, pending.Text);
        var state = JsonElement.Parse(pending.Text);
        Assert.True(state.GetProperty("stop").GetBoolean());
        Assert.Equal("pending_owner_review", state.GetProperty("status").GetString());
        Assert.Equal(2, state.GetProperty("stories_count").GetInt32());
        Assert.Contains("UI or CLI", state.GetProperty("message").GetString());
        Assert.DoesNotContain("Private ownership", pending.Text);
        Assert.False(_plans.Load(_chat.Id).IsReviewed);
        Assert.Empty(_store.Runs());
        Assert.Empty(_store.History(_chat.Id));
    }

    [Theory]
    [InlineData("review", "{}")]
    [InlineData("choose", "{}")]
    [InlineData("execute_shell_command", "{}")]
    [InlineData("manage_prd", """{"operation":"review"}""")]
    [InlineData("manage_prd", """{"operation":"mark_passed","story_ids":["US-001"]}""")]
    [InlineData("manage_prd", """{"operation":"delete","loop_dir":"../../","story_ids":["US-001"]}""")]
    [InlineData("manage_prd", """{"operation":"delete","revision":1,"story_ids":["US-001"]}""")]
    [InlineData("manage_prd", """{"operation":"add","story":{"id":"US-003","passes":true}}""")]
    [InlineData("manage_prd", """{"operation":"delete","operation":"review","story_ids":["US-001"]}""")]
    [InlineData("manage_prd", """{"operation":"delete","agent_id":"other","story_ids":["US-001"]}""")]
    [InlineData("proposal_choice", """{"data":"[]","chosen":1}""")]
    [InlineData("proposal_choice", """{"data":"[]","session_id":"other"}""")]
    [InlineData("proposal_choice", """{"data":"[]","confirmed":true}""")]
    [InlineData("proposal_choice", """{"data":"[]","expires_at":0}""")]
    [InlineData("proposal_choice", """{"data":"[[1]]"}""")]
    public async Task AModelCannotSupplyDecisionsScopeOrAPath(string tool, string args)
    {
        var plan = CreatePlan();
        string? before = _store.Setting(Key);
        var receipt = await _plans.ExecuteDraftAsync(_chat.Id, plan.Revision, new("t", tool, args), Token);
        Assert.True(receipt.IsError);
        Assert.Equal(before, _store.Setting(Key));
        Assert.Empty(_store.Runs());
        Assert.False(File.Exists(Path.Combine(_root.FullName, "prd.json")));
    }

    [Fact]
    public async Task CancellationBeforeOrDuringReviewCannotCreateARecord()
    {
        var call = new ToolCall("t", "manage_prd", Create());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _plans.ExecuteDraftAsync(_chat.Id, 0, call, new(true)));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var service = new CloudPlanService(_store, new CancelOnRead(source));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExecuteDraftAsync(_chat.Id, 0, call, source.Token));
        Assert.Null(_store.Setting(Key));
    }

    private sealed class CancelOnRead(CancellationTokenSource source) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            source.Cancel();
            return DateTimeOffset.UtcNow;
        }
    }
}
