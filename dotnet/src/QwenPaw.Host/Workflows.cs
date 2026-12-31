using System.Text;
using QwenPaw.Core;
using QwenPaw.Modes;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public bool ModesEnabled(string agentId) => Store.Setting("workflow-modes:" + Agent(agentId).Id) != null;

    public void EnableModes(string agentId, bool enabled)
    {
        var key = "workflow-modes:" + Agent(agentId).Id;
        if (enabled == (Store.Setting(key) != null)) return;
        Store.SetSetting(key, enabled ? Guid.NewGuid().ToString("N") : null);
    }

    private static void RequireModeChat(ChatSpec chat)
    {
        if (chat is not { UserId: "local", Source: "chat", Channel: "console" })
            throw new InvalidOperationException("Choose a local conversation for workflows.");
    }

    private ModeSession CurrentMode(ChatSpec chat, WorkflowMode mode)
    {
        RequireModeChat(chat);
        return Workflows.Status(chat.Id) is { } current && current.Mode == mode ? current :
            throw new InvalidOperationException($"No current {mode} workflow in this chat.");
    }

    public static string ModeHelp(WorkflowMode mode)
    {
        string example = mode switch
        {
            WorkflowMode.Autopilot => "/autopilot [--skip-qa] [--skip-validation] <objective>",
            WorkflowMode.Ralph => "/ralph [--critic architect|codex] [--no-deslop] <objective>",
            WorkflowMode.UltraQA => "/ultraqa --tests|--build|--lint|--typecheck|--custom \"command\" [--interactive]",
            WorkflowMode.Team => "/team [3:executor] <objective>",
            _ => "/ultrawork <objective>"
        };
        return $"{example}\n/{mode.ToString().ToLowerInvariant()} status|pause|resume|cancel|reset\n" +
            "Choose Tools on. Enable optional workflows in Goals and missions or with modes on. " +
            "Up to six phases run per message. Review each requested operation.";
    }

    public string? ModeControl(ChatSpec chat, ModeCommand command)
    {
        if (command.Action == "help") return ModeHelp(command.Mode);
        if (command.Action is "start" or "resume") return null;
        if (Store.GetChat(chat.Id) == null) return "No workflow in this chat.";
        var active = CurrentMode(Chat(chat.Id), command.Mode);
        if (command.Action == "reset")
        {
            if (active.Pending != null)
                throw new InvalidOperationException("Review the pending attempt in Goals and missions before clearing its record.");
            ResetMode(chat.Id, active.Id, active.Revision);
            return "Workflow record cleared. Existing chat and workspace files were preserved.";
        }
        return ModeSummary(command.Action switch
        {
            "pause" => Workflows.Pause(chat.Id, active.Id),
            "cancel" => Workflows.Cancel(chat.Id, active.Id),
            "status" => active,
            _ => throw new ArgumentException("Unknown workflow control.")
        });
    }

    public void ResetMode(string chatId, string id, long revision, string? reviewedAttemptId = null)
    {
        RequireModeChat(Chat(chatId));
        var s = Workflows.Status(chatId) ?? throw new InvalidOperationException("No workflow to clear.");
        if (!s.IsTerminal || s.Id != id || s.Revision != revision || s.Pending?.Id != reviewedAttemptId ||
            Runtime.Find(chatId) != null || s.Pending != null && !WorkersSettled(s, s.Pending))
            throw new InvalidOperationException("Review the latest terminal workflow after all workers have stopped.");
        Workflows.Reset(chatId, id, revision, reviewedAttemptId, s.Pending?.ChildIds);
    }

    public static string ModeSummary(ModeSession s)
    {
        var text = new StringBuilder();
        string phase = s.Phase == ModePhase.Completed ? "" : $" · {s.Phase}";
        text.AppendLine($"{s.Mode} · {s.Status}{phase} · {s.Iterations} {(s.Iterations == 1 ? "attempt" : "attempts")}");
        text.AppendLine($"Workflow {s.Id} · revision {s.Revision}");
        text.AppendLine(s.Objective);
        foreach (var progress in s.Stories)
        {
            var story = progress.Story;
            text.AppendLine($"[{(progress.Passed ? "x" : " ")}] {story.Id} · {story.Title}");
            if (!string.IsNullOrWhiteSpace(story.Description)) text.AppendLine(story.Description);
            foreach (var criterion in story.AcceptanceCriteria) text.AppendLine("  - " + criterion);
        }
        if (!string.IsNullOrWhiteSpace(s.LastEvidence)) text.AppendLine().AppendLine(s.LastEvidence);
        if (!string.IsNullOrWhiteSpace(s.Reason) && s.Reason != s.LastEvidence) text.AppendLine(s.Reason);
        if (s.Pending is { } pending)
            text.AppendLine($"Pending attempt {pending.Id} · workers {string.Join(", ", pending.ChildIds)}");
        if (!s.IsTerminal && s.Status != ModeStatus.Running)
            text.AppendLine($"Review the record and workspace before continuing with /{s.Mode.ToString().ToLowerInvariant()} resume.");
        return text.ToString().TrimEnd();
    }

    public LiveRun StartMode(string chatId, string input, ModeCommand command, RunOptions options,
        ModeSession? reviewed = null)
    {
        var chat = Chat(chatId);
        RequireModeChat(chat);
        var key = "workflow-modes:" + chat.AgentId;
        var grant = Store.Setting(key) ?? throw new InvalidOperationException(
            "Enable optional workflows in Goals and missions or with modes on.");
        if (!Agent(chat.AgentId).ToolsEnabled || !options.IncludeWorkspace || !options.EnableTools ||
            !options.AllowDelegation || options.AllowedTools != null || options.DirectSkillOnly ||
            !options.IncludeWorkspaceContext || options.ScopedTools.Count != 0 || ActiveAdvisor(chat) != null)
            throw new InvalidOperationException("Choose Tools on, end sharing and turn off Advisor before running a workflow.");
        if (command.Action is not ("start" or "resume"))
            throw new ArgumentException("Use workflow controls for this command.");
        if (WorkspaceService.ContainsCredentials(input))
            throw new ArgumentException("Keep credentials out of workflow objectives and checks.");
        var prior = command.Action == "resume" ? CurrentMode(chat, command.Mode) : null;
        if (reviewed != null && (reviewed.Id != prior?.Id || reviewed.Revision != prior.Revision))
            throw new InvalidOperationException("The workflow changed. Review it again before continuing.");
        bool Authorized() => Store.Setting(key) == grant && Store.GetChat(chatId) is { Archived: false } saved &&
            saved.AgentId == chat.AgentId && Agent(chat.AgentId).ToolsEnabled;
        return Runtime.StartWorkflow(chatId, input, options, async (turn, ct) =>
        {
            if (!Authorized()) throw new InvalidOperationException("Workflow settings changed.");
            ModeSession session;
            if (prior == null) session = Workflows.Start(chatId, command);
            else if (prior.Status == ModeStatus.Ready)
            {
                session = CurrentMode(chat, command.Mode);
                if (session.Id != prior.Id || session.Revision != prior.Revision)
                    throw new InvalidOperationException("Review the updated workflow before continuing.");
            }
            else session = Workflows.Resume(chatId, prior.Id, prior.Revision);
            bool reviewPlan = session is { Mode: WorkflowMode.Ralph, Phase: ModePhase.Prd };
            var callbacks = new ModeHost(
                (step, stop) => DispatchModeAsync(turn, step, options.Interactive, Authorized, stop),
                CheckModeIntegrationAsync, ReconcileModeAsync);
            var outcome = await Workflows.RunAsync(chatId, session.Id, callbacks, ct,
                maxSteps: reviewPlan ? 1 : 6).ConfigureAwait(false);
            return outcome.Status == ModeStatus.Completed
                ? $"{outcome.Mode} · Completed\n\n{outcome.LastEvidence}"
                : ModeSummary(outcome);
        });
    }
}
