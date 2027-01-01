using System.Text.Json;
using QwenPaw.Advisor;
using QwenPaw.Batch;
using QwenPaw.Core;
using QwenPaw.Data;
using QwenPaw.Loops;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Visual;
using QwenPaw.Workspace;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public void ToolCatalogReadsOnlyMetadataEvenWithUnusableServiceSettings()
    {
        var agent = _host.CurrentAgent;
        _host.Store.SaveAgent(agent with { Instructions = "fixture-private-instructions" });
        _host.Store.SetSetting("mcp:" + agent.Id, "cannot deserialize this connector");
        _host.Store.SetSetting("powercontext:" + agent.Id, "fixture-memory-connection");
        string path = Path.Combine(_root.FullName, "workspaces");
        Assert.False(Directory.Exists(path));
        var snapshot = _host.ToolCatalog(agent.Id);
        Assert.Equal(agent.Id, snapshot.AgentId);
        Assert.Equal(snapshot.Tools.Count, snapshot.Tools.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(snapshot.Tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
        var search = snapshot.Tools.Single(t => t.Id == "memory_search");
        Assert.True(search.RequiresApproval);
        Assert.Equal(ToolAvailability.Conditional, search.Availability);
        Assert.Equal(ToolAvailability.Conditional, snapshot.Tools.Single(t => t.Id == "memory_remember").Availability);
        var json = JsonSerializer.Serialize(snapshot, PawHost.Json);
        Assert.DoesNotContain("fixture-private-instructions", json);
        Assert.DoesNotContain("fixture-memory-connection", json);
        _host.ChangeTools(snapshot, false, "memory_search");
        Assert.False(Directory.Exists(path));
        Assert.Empty(_host.Store.Runs());
    }

    [Fact]
    public void ToolCatalogMatchesNativeIdsAndBaseApprovals()
    {
        var agent = _host.CurrentAgent with { ShellEnabled = true };
        _host.Store.SaveAgent(agent);
        var tools = _host.ToolCatalog(agent.Id).Tools.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var workspace = _host.Workspace(agent.Id);
        foreach (var definition in workspace.Tools.Concat([
            RecallHistory.Definition, HistoryAnalysis.Definition, VisualRecall.Definition,
            AdvisorRun.ConsultTool, ToolBatch.Definition]))
        {
            Assert.True(tools.ContainsKey(definition.Name), definition.Name);
            Assert.Equal(definition.RequiresApproval, tools[definition.Name].RequiresApproval);
        }
        Assert.Equal(ToolAvailability.Ready, tools["execute_shell_command"].Availability);
        Assert.Equal(ToolAvailability.OtherAgent, tools["delegate_to_agent"].Availability);
        Assert.True(tools["delegate_to_agent"].RequiresApproval);
        Assert.Equal(ToolAvailability.LoopOff, tools["run_tool_batch"].Availability);
        Assert.Equal(ToolAvailability.HistoryQueries, tools["recall_history_sql"].Availability);
        Assert.Equal(ToolAvailability.IntegrationOff, tools["memory_remember"].Availability);
        Assert.DoesNotContain("run_code", tools.Keys);
        Assert.DoesNotContain("desktop_screenshot", tools.Keys);
        _host.Store.CreateAgent(agent with { Id = "peer", Name = "Peer" });
        new LoopOptions(ToolBatches: true).Save(_host.Store, agent.Id);
        new ScrollOptions(EnableHistoryQueries: true).Save(_host.Store, agent.Id);
        var active = _host.ToolCatalog(agent.Id).Tools.ToDictionary(t => t.Id, StringComparer.Ordinal);
        foreach (var id in new[] { "list_agents", "delegate_to_agent", "run_tool_batch", "recall_history_sql" })
            Assert.Equal(ToolAvailability.Ready, active[id].Availability);
    }

    [Fact]
    public void ToolCatalogBulkPreferencesPreserveIndependentGrantsAndUnknownIds()
    {
        string[] unknown = ["future_tool", "MCP-report", "READ_FILE"];
        var agent = _host.CurrentAgent with { DisabledTools = [.. unknown, "read_file", "read_file"] };
        var other = agent with { Id = "other", Name = "Other" };
        _host.Store.SaveAgent(agent);
        _host.Store.CreateAgent(other);
        _host.SaveSecurity(agent.Id, new WorkspaceSecurityOptions(DeniedTools: ["edit_file"]));
        new ScrollOptions(Enabled: false).Save(_host.Store, agent.Id);
        var before = _host.ToolCatalog(agent.Id);
        var off = _host.ChangeTools(before, false);
        Assert.All(off.Tools, t => Assert.False(t.Enabled));
        Assert.True(off.ToolsEnabled);
        Assert.Equal(other.DisabledTools, _host.Agent(other.Id).DisabledTools);
        var restored = _host.ChangeTools(off, true);
        Assert.All(restored.Tools, t => Assert.True(t.Enabled));
        Assert.Equal(unknown, _host.Agent(agent.Id).DisabledTools);
        Assert.Equal(ToolAvailability.Security, restored.Tools.Single(t => t.Id == "edit_file").Availability);
        Assert.Equal(ToolAvailability.Shell, restored.Tools.Single(t => t.Id == "execute_shell_command").Availability);
        Assert.All(restored.Tools.Where(t => t.Id.StartsWith("recall_", StringComparison.Ordinal)),
            t => Assert.Equal(ToolAvailability.Scroll, t.Availability));
        Assert.DoesNotContain(_host.SelectableTools(agent.Id),
            t => t.Name is "execute_shell_command" or "edit_file" or "recall_history");
        Assert.False(_host.Agent(agent.Id).ShellEnabled);
        Assert.False(ScrollOptions.Load(_host.Store, agent.Id).Enabled);
        _host.Store.SaveAgent(_host.Agent(agent.Id) with { ToolsEnabled = false });
        var masterOff = _host.ChangeTools(_host.ToolCatalog(agent.Id), true);
        Assert.False(masterOff.ToolsEnabled);
        Assert.All(masterOff.Tools, t => Assert.Equal(ToolAvailability.ToolsOff, t.Availability));
        Assert.Empty(_host.SelectableTools(agent.Id));
    }

    [Fact]
    public void ToolCatalogRejectsInvalidIdsAndTracksScrollDependencies()
    {
        var agent = _host.CurrentAgent;
        var snapshot = _host.ToolCatalog(agent.Id);
        foreach (var invalid in new[] { "", "*", "READ_FILE", " read_file", "mcp_unknown" })
            Assert.Throws<ArgumentException>(() => _host.ChangeTools(snapshot, false, invalid));
        Assert.Null(_host.Agent(agent.Id).DisabledTools);
        var updated = _host.ChangeTools(snapshot, false, "recall_history");
        Assert.False(updated.Tools.Single(t => t.Id == "recall_history").Enabled);
        Assert.All(updated.Tools.Where(t => t.Id is "recall_context" or "recall_history_sql"),
            t => Assert.Equal(ToolAvailability.Recall, t.Availability));
        Assert.True(ScrollOptions.Load(_host.Store, agent.Id).Enabled);
        _host.ChangeTools(updated, false, "recall_history");
        Assert.Equal(["recall_history"], _host.Agent(agent.Id).DisabledTools ?? []);
    }

    [Fact]
    public void ToolCatalogMergesUnrelatedEditsButRejectsStalePreferencesAndDeletedAgents()
    {
        var original = _host.CurrentAgent;
        var first = _host.ToolCatalog(original.Id);
        using var concurrent = new PawStore(_root.FullName);
        var edited = original with { Name = "Changed in another window", Instructions = "Keep this change", MaxSteps = 17 };
        concurrent.SaveAgent(edited);
        var saved = _host.ChangeTools(first, false, "read_file");
        var current = concurrent.Agents().Single(a => a.Id == original.Id);
        Assert.Equal(edited, current with { DisabledTools = null });
        Assert.Equal(["read_file"], current.DisabledTools ?? []);
        concurrent.UpdateDisabledTools(current, ["read_file", "future_tool"]);
        Assert.Throws<InvalidOperationException>(() => _host.ChangeTools(saved, true));
        Assert.Equal(["read_file", "future_tool"], _host.Agent(original.Id).DisabledTools ?? []);
        var pending = _host.ToolCatalog(original.Id);
        concurrent.DeleteAgent(original.Id);
        Assert.Throws<InvalidOperationException>(() => _host.ChangeTools(pending, false));
        Assert.Empty(_host.Store.Agents());
    }
}
