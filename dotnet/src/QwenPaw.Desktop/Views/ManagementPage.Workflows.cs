using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Modes;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Border WorkflowSettings()
    {
        var enabled = Toggle("Enable optional workflows for " + Agent.Name, Host.ModesEnabled(_agentId));
        var mode = Select(Enum.GetNames<WorkflowMode>(), nameof(WorkflowMode.Autopilot));
        var hint = Text("");
        var start = ActionButton("Prepare in chat", () =>
        {
            var name = (string)mode.SelectedItem!;
            _shell.PrepareMode(name.ToLowerInvariant() + (name == "UltraQA" ? " --tests" : ""));
        });
        var choose = Stack(Row(mode, start), hint);
        void Explain()
        {
            choose.IsVisible = enabled.IsChecked == true;
            hint.Text = (string)mode.SelectedItem! switch
            {
                "Ralph" => "Review a plan, then work through its stories and check each result.",
                "UltraQA" => "Check a build or test suite. An unsuccessful check starts diagnosis and repair. Requires shell access.",
                "Ultrawork" => "Compare independent inspections and let one worker combine the findings.",
                "Team" => "Plan and specify the work, then have the team implement and review the result.",
                _ => "Expand the objective, plan work, implement, test, review and clean up. QA requires shell access."
            };
        }
        Explain();
        mode.SelectionChanged += (_, _) => Explain();
        enabled.IsCheckedChanged += (_, _) => _shell.Guard(() =>
        {
            Host.EnableModes(_agentId, enabled.IsChecked == true);
            Explain();
        });

        var panel = Stack(Text("Optional workflows", "section"), enabled,
            Text("Each message can run up to six phases with several model calls per phase. " +
                "Workers share this agent’s workspace. Requested edits and shell commands still require approval."), choose);
        if (_shell.Chat is { Channel: "console", Source: "chat", UserId: "local" } chat &&
            chat.AgentId == _agentId && Host.Workflows.Status(chat.Id) is { } current)
        {
            var actions = Row(ActionButton("View workflow", async () =>
                await WindowActions.DialogAsync(Owner, current.Mode.ToString(), Selectable(PawHost.ModeSummary(current)), "Close")));
            if (current.Status == ModeStatus.Running)
                actions.Children.Add(ActionButton("Pause workflow", async () =>
                {
                    Host.Workflows.Pause(chat.Id, current.Id);
                    await ReloadAsync("Pause requested.");
                }));
            else if (!current.IsTerminal)
                actions.Children.Add(ActionButton("Review and continue", async () =>
                {
                    if (await WindowActions.DialogAsync(Owner, "Review workflow",
                        Selectable(PawHost.ModeSummary(current)), "Continue")) _shell.ResumeWorkflow(current);
                }, "primary"));
            if (!current.IsTerminal)
                actions.Children.Add(ActionButton("Cancel workflow", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Cancel this workflow?", current.Objective, "Cancel workflow")) return;
                    Host.Workflows.Cancel(chat.Id, current.Id);
                    await ReloadAsync("Cancellation requested.");
                }));
            else actions.Children.Add(ActionButton("Clear workflow", async () =>
            {
                if (!await WindowActions.DialogAsync(Owner, "Clear this workflow record?",
                    Selectable(PawHost.ModeSummary(current)), "Clear record")) return;
                Host.ResetMode(chat.Id, current.Id, current.Revision, current.Pending?.Id);
                await ReloadAsync("Workflow record cleared. Existing files and chats were preserved.");
            }));
            panel.Children.Add(Text($"{current.Mode} · {current.Status} · {current.Phase}", "label"));
            panel.Children.Add(actions);
        }
        return new Border { Classes = { "card" }, Child = panel };
    }
}
