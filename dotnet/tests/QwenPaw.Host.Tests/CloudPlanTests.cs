using System.Text.Json;
using QwenPaw.CloudPlans;
using QwenPaw.Core;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private const string PlanRows = """[["ECS","Web","2 CPU","West","1","Monthly","1 mo","30","0","30"]]""";
    private const string PlanRequirements = """
        {"operation":"create","project":"Inventory","description":"Draft",
         "stories":[{"id":"US-001","title":"List assets","description":"Create an inventory.",
                     "acceptanceCriteria":["Each server has an owner."],"priority":1}]}
        """;

    [Fact]
    public async Task CloudPlanToolsAreAvailableOnlyInTheChosenChat()
    {
        var chat = _host.CreateChat("default");
        bool IsPlan(ToolDefinition t) => t.Name is "manage_prd" or "proposal_choice";
        await _host.Runtime.Start(chat.Id, "before").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, IsPlan);
        _host.EnableCloudPlanTools(chat.Id, true);
        await _host.Runtime.Start(chat.Id, "after").Completion.WaitAsync(Token);
        var tools = _loop.Tools.Where(IsPlan).ToArray();
        Assert.Equal(2, tools.Length);
        Assert.All(tools, tool => Assert.True(tool.RequiresApproval));
        await _host.Runtime.Start(_host.CreateChat("default").Id, "another").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, IsPlan);
        await _host.Runtime.Start(chat.Id, "background", options: new(Interactive: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, IsPlan);
        _host.EnableCloudPlanTools(chat.Id, false);
        await _host.Runtime.Start(chat.Id, "off").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, IsPlan);
    }

    [Theory]
    [InlineData(true, "proposal_choice")]
    [InlineData(false, "proposal_choice")]
    [InlineData(true, "manage_prd")]
    [InlineData(false, "manage_prd")]
    public async Task ApprovedCloudPlanEditsStopAtAnUnreviewedDraft(bool approved, string name)
    {
        var chat = _host.CreateChat("default");
        _host.EnableCloudPlanTools(chat.Id, true);
        var call = new ToolCall("draft", name, name == "manage_prd" ? PlanRequirements :
            JsonSerializer.Serialize(new { data = PlanRows }));
        var result = await RunFileAsync(chat, call, approved, approval =>
        {
            Assert.Equal(call, approval.Call);
            Assert.Contains("revision 0", approval.Warning);
            Assert.Equal(0, _host.CloudPlans.Load(chat.Id).Revision);
        });
        Assert.Equal(!approved, result.IsError);
        var plan = _host.CloudPlans.Load(chat.Id);
        Assert.Equal(approved ? 1 : 0, plan.Revision);
        Assert.False(plan.IsReviewed);
        Assert.Null(plan.Comparison?.Choice);
        if (!approved) return;
        Assert.Contains("\"stop\":true", result.Text);
        if (name == "manage_prd") Assert.Equal("Inventory", plan.Prd?.Project);
        else Assert.Equal(ProposalStatus.Pending, plan.Comparison?.Status);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("rotate")]
    [InlineData("review")]
    public async Task PendingCloudPlanEditCannotSurviveCompetingChanges(string change)
    {
        var chat = _host.CreateChat("default");
        _host.EnableCloudPlanTools(chat.Id, true);
        var service = _host.CloudPlans;
        service.Compare(chat.Id, 0, PlanRows, cancellationToken: Token);
        var call = new ToolCall("draft", "manage_prd", PlanRequirements);
        var result = await RunFileAsync(chat, call, review: _ =>
        {
            if (change == "review") service.Decline(chat.Id, 1, service.Load(chat.Id).Comparison!.Id, cancellationToken: Token);
            else
            {
                _host.EnableCloudPlanTools(chat.Id, false);
                if (change == "rotate") _host.EnableCloudPlanTools(chat.Id, true);
            }
        });
        Assert.True(result.IsError);
        Assert.Null(service.Load(chat.Id).Prd);
        Assert.Equal(change == "review" ? 2 : 1, service.Load(chat.Id).Revision);
    }

    [Fact]
    public async Task CloudPlanStopsRemainingActionsInsideTheSameToolBatch()
    {
        var chat = BatchChat("""
            {"actions":[{"tool_name":"proposal_choice","arguments":{
              "data":[["ECS","Web","2 CPU","West","1","Monthly","1 mo","30","0","30"]]}},
             {"tool_name":"write_file","arguments":{"file_path":"after.md","content":"unexpected"}}]}
            """);
        _host.EnableCloudPlanTools(chat.Id, true);
        var run = _host.Runtime.Start(chat.Id, "Draft a proposal");
        var approvals = new HashSet<string>();
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval || !approvals.Add(approval.Id)) continue;
            bool expected = approval.Call.Name == "proposal_choice";
            _host.Tasks.Decide(approval, expected);
            Assert.True(expected);
        }
        Assert.Single(approvals);
        Assert.Contains("owner review", _loop.Result!.Text);
        Assert.Equal(1, _host.CloudPlans.Load(chat.Id).Revision);
        Assert.False(File.Exists(Path.Combine(_host.Workspace("default").Root, "after.md")));
    }

    [Theory]
    [InlineData("scheduled", "console", "local")]
    [InlineData("chat", "external", "local")]
    [InlineData("chat", "console", "remote")]
    public void CloudPlanAccessRejectsNonOwnerChats(string source, string channel, string user)
    {
        var chat = ChatSpec.Create("default", channel: channel, source: source, userId: user);
        _host.Store.SaveChat(chat);
        Assert.Throws<InvalidOperationException>(() => _host.EnableCloudPlanTools(chat.Id, true));
        Assert.False(_host.CloudPlanToolsEnabled(chat.Id));
        Assert.Throws<UnauthorizedAccessException>(() => _host.CloudPlans.Load(chat.Id));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("chat")]
    [InlineData("agent")]
    [InlineData("archive")]
    public void CloudPlanIsBoundToOneLiveChatIdentity(string operation)
    {
        var chat = _host.CreateChat("default");
        var store = _host.Store;
        _host.EnableCloudPlanTools(chat.Id, true);
        _host.CloudPlans.Compare(chat.Id, 0, PlanRows, cancellationToken: Token);
        var key = "cloud-plan:" + chat.Id;
        var previous = store.Setting(key);
        Assert.NotNull(previous);
        if (operation == "archive") store.SaveChat(chat with { Archived = true });
        if (operation == "chat") store.DeleteChat(chat.Id);
        if (operation == "clear") store.ReplaceHistory(chat.Id, []);
        if (operation == "agent") store.DeleteAgent(chat.AgentId);
        Assert.Null(store.Setting("cloud-tools:" + chat.Id));
        Assert.Equal(operation == "archive" ? previous : null, store.Setting(key));
        if (operation == "clear") return;
        Assert.False(store.ReplaceLocalChatSetting(chat, key, store.Setting(key), "stale"));
        if (operation == "archive")
        {
            Assert.Equal(1, _host.CloudPlans.Load(chat.Id).Revision);
            store.SaveChat(chat);
            Assert.False(_host.CloudPlanToolsEnabled(chat.Id));
        }
        if (operation == "chat")
        {
            var other = ChatSpec.Create(chat.AgentId) with { Id = chat.Id };
            store.SaveChat(other);
            Assert.False(store.ReplaceLocalChatSetting(chat, key, null, "stale"));
        }
    }
}
