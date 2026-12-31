using QwenPaw.Core;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    public ToolReview Review(ToolCall call)
    {
        var report = InspectTool(call);
        var findings = report.Findings.Select(item => $"{item.RuleId} · {item.Message}").ToList();
        if (call.Name == "execute_shell_command" && report.Decision != WorkspaceGuardDecision.Deny)
            findings.Insert(0, Isolation == WorkspaceIsolation.Required
                ? "This command runs on a read-only workspace snapshot without network access."
                : "This command runs with your OS permissions and can access files outside the workspace.");
        return new(report.Decision == WorkspaceGuardDecision.Deny,
            findings.Count == 0 ? null : string.Join('\n', findings));
    }
}
