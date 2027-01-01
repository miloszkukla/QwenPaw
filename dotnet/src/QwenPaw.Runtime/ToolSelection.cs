using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime;

/// <summary>Explicitly selected built-ins for a local turn. Discovery never opens a connector.</summary>
public static class ToolSelection
{
    private static readonly string[] Names =
    [
        "read_file", "list_files", "glob_search", "grep_search", "get_current_time",
        "list_skills", "read_skill", "recall_history", "write_file", "append_file", "edit_file",
        "execute_shell_command"
    ];

    public static IReadOnlyList<ToolDefinition> Choices(AgentProfile agent, ScrollOptions settings,
        IReadOnlyList<ToolDefinition> workspace, bool interactive = true)
    {
        if (!agent.ToolsEnabled) return [];
        var choices = new List<ToolDefinition>();
        foreach (var name in Names)
        {
            if (agent.DisabledTools?.Contains(name) == true) continue;
            if (name == "execute_shell_command" && (!agent.ShellEnabled || !interactive)) continue;
            if (name == RecallHistory.Definition.Name)
            {
                if (settings.Enabled) choices.Add(RecallHistory.Definition);
            }
            else if (workspace.FirstOrDefault(t => t.Name == name) is { } tool && (interactive || !tool.RequiresApproval))
                choices.Add(tool);
        }
        return choices;
    }

    public static int Estimate(ToolDefinition tool)
    {
        var counter = QwenTokenCounter.Instance;
        return 8 + counter.Count(tool.Name) + counter.Count(tool.Description) + counter.Count(tool.Schema);
    }

    internal static string[] NamesFor(IEnumerable<string> names)
    {
        var selected = names.Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0 || selected.Any(n => !Names.Contains(n, StringComparer.Ordinal)))
            throw new ArgumentException("Choose a built-in tool from the list in chat --list-tools.");
        return selected;
    }

    public static void Check(IReadOnlyList<ToolDefinition> choices, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0 || selected.Any(n => choices.All(tool => tool.Name != n)))
            throw new InvalidOperationException("A selected tool is unavailable. Check this agent’s tools and approvals.");
    }

    internal static void Validate(RunOptions options, ChatSpec chat, AgentProfile agent, ScrollOptions settings)
    {
        if (options.AllowedTools == null || !options.EnableTools || !agent.ToolsEnabled || options.AllowDelegation ||
            options.Advice != null || options.RequiredSkill != null || options.IncludeWorkspaceContext ||
            options.VisualEffort != null || options.InteractiveAnswers || options.ScopedTools.Count != 0 ||
            chat is not { Channel: "console", Source: "chat", UserId: "local" })
            throw new InvalidOperationException("Selected tools require an ordinary local chat without other task modes.");
        var selected = NamesFor(options.AllowedTools);
        if (selected.Any(name => agent.DisabledTools?.Contains(name) == true) ||
            selected.Contains(RecallHistory.Definition.Name) && !settings.Enabled ||
            selected.Contains("execute_shell_command") && !agent.ShellEnabled ||
            selected.Any(n => n != RecallHistory.Definition.Name) != options.IncludeWorkspace)
            throw new InvalidOperationException("A selected tool is no longer available for this agent.");
    }
}
