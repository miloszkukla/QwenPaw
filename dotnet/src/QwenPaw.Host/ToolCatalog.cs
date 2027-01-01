using QwenPaw.Advisor;
using QwenPaw.AgentImport;
using QwenPaw.Batch;
using QwenPaw.Core;
using QwenPaw.Data;
using QwenPaw.Loops;
using QwenPaw.Scroll;
using QwenPaw.Visual;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

/// <summary>Independent of the per-tool preference. Ready means the catalog knows of no further gate.</summary>
public enum ToolAvailability
{
    Ready, ToolsOff, Security, Shell, Scroll, HistoryQueries, Recall, OtherAgent, LoopOff, IntegrationOff,
    Conditional, FileAccess
}

public sealed record ToolCatalogItem(string Id, string Group, string Description, bool RequiresApproval,
    bool Enabled, ToolAvailability Availability);

public sealed class ToolCatalogSnapshot
{
    internal ToolCatalogSnapshot(PawHost owner, AgentProfile agent, ToolCatalogItem[] tools)
    {
        Owner = owner;
        Expected = agent;
        Tools = Array.AsReadOnly(tools);
    }

    internal PawHost Owner { get; }
    internal AgentProfile Expected { get; }
    public string AgentId => Expected.Id;
    public bool ToolsEnabled => Expected.ToolsEnabled;
    public IReadOnlyList<ToolCatalogItem> Tools { get; }
}

public sealed partial class PawHost
{
    private sealed record CatalogSpec(string Id, string Group, string Description, bool RequiresApproval,
        ToolAvailability Availability = ToolAvailability.Ready);

    /// <summary>Reads stored preferences and static metadata without binding any tool or opening a workspace.</summary>
    public ToolCatalogSnapshot ToolCatalog(string agentId)
    {
        var agent = Agent(agentId);
        var disabled = (agent.DisabledTools ?? []).ToHashSet(StringComparer.Ordinal);
        var specs = BuiltInCatalog(agent, disabled).Concat(IntegrationCatalog(agentId));
        var items = specs.Select(spec => new ToolCatalogItem(spec.Id, spec.Group, spec.Description,
            spec.RequiresApproval, !disabled.Contains(spec.Id),
            agent.ToolsEnabled ? spec.Availability : ToolAvailability.ToolsOff)).ToArray();
        return new(this, agent, items);
    }

    /// <summary>A null tool ID changes every catalogued preference, including those hidden by search.</summary>
    public ToolCatalogSnapshot ChangeTools(ToolCatalogSnapshot snapshot, bool enabled, string? toolId = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!ReferenceEquals(snapshot.Owner, this))
            throw new InvalidOperationException("Reload tool settings in the current profile.");
        var ids = snapshot.Tools.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        if (toolId != null && !ids.Contains(toolId))
            throw new ArgumentException("Choose an exact built-in tool ID.", nameof(toolId));
        var previous = snapshot.Expected.DisabledTools ?? [];
        // Never normalize, drop or enable saved IDs owned by another extension or a newer version.
        var next = enabled
            ? previous.Where(id => toolId == null ? !ids.Contains(id) : id != toolId).ToArray()
            : previous.Concat(snapshot.Tools.Where(t => t.Enabled && (toolId == null || t.Id == toolId))
                .Select(t => t.Id)).ToArray();
        AgentImporter.CoordinateAgentChange(snapshot.AgentId, () => Store.UpdateDisabledTools(snapshot.Expected, next));
        return ToolCatalog(snapshot.AgentId);
    }

    private IEnumerable<CatalogSpec> BuiltInCatalog(AgentProfile agent, HashSet<string> disabled)
    {
        var security = ReadSecurity(Store.Setting("security:" + agent.Id));
        var restricted = (security.DeniedTools ?? []).ToHashSet(StringComparer.Ordinal);
        var memory = Store.MemoryConnection(agent.Id);
        CatalogSpec WorkspaceTool(string id, string group, string description, bool approval = false,
            ToolAvailability gate = ToolAvailability.Ready) =>
            new(id, group, description, approval, restricted.Contains(id) ? ToolAvailability.Security : gate);

        yield return WorkspaceTool("list_files", "Files", "List files and folders in the workspace.");
        yield return WorkspaceTool("read_file", "Files", "Read a workspace text file or a range of lines.");
        yield return WorkspaceTool("write_file", "Files", "Create or overwrite a workspace text file.", true);
        yield return WorkspaceTool("append_file", "Files", "Append text to a workspace file.", true);
        yield return WorkspaceTool("edit_file", "Files", "Replace exact text in a workspace file.", true);
        yield return WorkspaceTool("glob_search", "Files", "Find files by path pattern.");
        yield return WorkspaceTool("grep_search", "Files", "Search workspace file contents.");
        yield return WorkspaceTool("list_skills", "Files", "List enabled skills.");
        yield return WorkspaceTool("read_skill", "Files", "Read an enabled skill’s instructions.");
        yield return WorkspaceTool("save_skill", "Files", "Save a skill for separate review and activation.", true);
        yield return WorkspaceTool("get_current_time", "Runtime", "Read the time locally or in a named time zone.");
        yield return WorkspaceTool("execute_shell_command", "Runtime",
            security.Isolation == WorkspaceIsolation.Required
                ? "Run a command only in the required isolated environment."
                : "Run a host command that may access files outside the workspace.", true,
            !agent.ShellEnabled ? ToolAvailability.Shell : security.Isolation == WorkspaceIsolation.Required
                ? ToolAvailability.Conditional : ToolAvailability.Ready);
        yield return WorkspaceTool("memory_search", "Memory", "Search notes or the configured memory service.",
            memory != null, memory == null ? ToolAvailability.Ready : ToolAvailability.Conditional);
        yield return WorkspaceTool("memory_list_tags", "Memory", "List local memory tags and counts.");
        yield return new("memory_remember", "Memory", "Save one memory through PowerContext.", true,
            memory?.PowerContext == true ? ToolAvailability.Conditional : ToolAvailability.IntegrationOff);

        var scroll = ScrollOptions.Load(Store, agent.Id);
        var recall = !scroll.Enabled ? ToolAvailability.Scroll :
            disabled.Contains(RecallHistory.Definition.Name) ? ToolAvailability.Recall : ToolAvailability.Ready;
        yield return new(RecallHistory.Definition.Name, "Memory", "Recall original messages from chat history.",
            RecallHistory.Definition.RequiresApproval, scroll.Enabled ? ToolAvailability.Ready : ToolAvailability.Scroll);
        yield return new(HistoryAnalysis.Name, "Memory", "Query chat history with read-only SQL.",
            HistoryAnalysis.Definition.RequiresApproval, recall != ToolAvailability.Ready ? recall :
                !scroll.EnableHistoryQueries ? ToolAvailability.HistoryQueries : ToolAvailability.Ready);
        yield return new(VisualRecall.Definition.Name, "Memory", "Recover source text from visual history.",
            VisualRecall.Definition.RequiresApproval, recall != ToolAvailability.Ready ? recall : ToolAvailability.Conditional);

        var peer = Store.Agents().Any(a => a.Id != agent.Id) ? ToolAvailability.Ready : ToolAvailability.OtherAgent;
        yield return new("list_agents", "Agents", "List other local agents.", false, peer);
        yield return new("delegate_to_agent", "Agents", "Ask another local agent to handle a task.", true, peer);
        yield return new(AdvisorRun.ConsultTool.Name, "Agents", "Request advice during an Advisor session.",
            AdvisorRun.ConsultTool.RequiresApproval,
            Advice(agent.Id) is { Enabled: true, OnDemandEnabled: true, MaxConsults: > 0 }
                ? ToolAvailability.Conditional : ToolAvailability.IntegrationOff);
        yield return new("get_token_usage", "Runtime", "Inspect token usage within the permitted scope.", false);
        yield return new(ToolBatch.Name, "Runtime", "Run a batch of actions with separate approval checks.",
            ToolBatch.Definition.RequiresApproval, LoopOptions.Load(Store, agent.Id).ToolBatches
                ? ToolAvailability.Ready : ToolAvailability.LoopOff);
        yield return new("background_tool_result", "Runtime", "Read a background tool result in this chat.", false,
            ToolAvailability.Conditional);
    }
}
