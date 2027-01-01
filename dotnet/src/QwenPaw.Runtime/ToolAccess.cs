using QwenPaw.Batch;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime;

public sealed partial class PawRuntime
{
    // Revocation can narrow the definitions advertised at the start of this turn.
    // Granting access never adds a new callable name to an existing turn.
    private string? ToolRestriction(ChatSpec chat, string name, bool nested)
    {
        const string changed = "Tool permissions changed. Review the agent’s tools before starting a new turn.";
        var current = _store.GetAgent(chat.AgentId);
        if (current?.ToolsEnabled != true) return changed;
        var disabled = current.DisabledTools ?? [];
        if (name is "recall_history" or "recall_history_sql" or "recall_context")
        {
            var settings = ScrollOptions.Load(_store, chat.AgentId);
            if (!settings.Enabled || disabled.Contains(name) || disabled.Contains("recall_history") ||
                name == "recall_history_sql" && !settings.EnableHistoryQueries)
                return "History access has changed. Start a new turn after reviewing Scroll settings.";
        }
        if (disabled.Contains(name) || name == "execute_shell_command" && !current.ShellEnabled) return changed;
        if ((nested || name == ToolBatch.Name) &&
            (disabled.Contains(ToolBatch.Name) || !LoopOptions.Load(_store, chat.AgentId).ToolBatches)) return changed;
        return null;
    }
}
