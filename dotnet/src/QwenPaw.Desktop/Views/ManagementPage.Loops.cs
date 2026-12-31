using Avalonia.Controls;
using QwenPaw.Loops;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void LoopSettings()
    {
        var current = LoopOptions.Load(Host.Store, _agentId);
        var repetition = Toggle("Stop repeated tool calls", current.Repetition);
        var batches = Toggle("Allow tool batches with separate approvals for each action", current.ToolBatches);
        var complete = Toggle("Review text-only answers", current.CompletionCheck);
        var propose = Toggle("Let this agent propose goals for approval", current.CreateGoal);
        var prompt = Entry(current.Prompt, lines: 2);
        var count = Entry(current.Reminders.ToString());
        var completion = Stack(Field("Review instructions", prompt), Field("Extra checks per turn (1–10)", count));
        completion.IsVisible = current.CompletionCheck;
        complete.IsCheckedChanged += (_, _) => completion.IsVisible = complete.IsChecked == true;
        Add(Pair(Text("Goals and missions", "title"), Row(ActionButton("Back to chat", () => _shell.Navigate("Chat")),
            ActionButton("Refresh", () => ReloadAsync()))),
            Columns(Card(Text("Goal", "section"),
                    Text("Set an objective. An independent reviewer checks the worker’s result against your request."),
                    ActionButton("Set a goal", () => _shell.PrepareMode("goal"))),
                Card(Text("Mission", "section"),
                    Text("Review a plan first. Each story gets a fresh worker and verifier. File changes need your approval."),
                    ActionButton("Plan a mission", () => _shell.PrepareMode("mission")))),
            AdvisorSettings(),
            WorkflowSettings(),
            Card(Text("Regular chat · " + Agent.Name, "section"), repetition, batches, propose, complete, completion,
                Text("Each extra check uses another model request. The turn’s step limit still applies.", "muted"),
                ActionButton("Save settings", async () =>
                {
                    new LoopOptions(repetition.IsChecked == true, complete.IsChecked == true, int.Parse(Value(count)),
                        Value(prompt), propose.IsChecked == true, batches.IsChecked == true).Save(Host.Store, _agentId);
                    await ReloadAsync("Loop settings saved.");
                })));
        if (_shell.Chat is not { } chat || chat.AgentId != _agentId)
        {
            Add(Text("Select a conversation to review its task history."));
            return;
        }
        Add(Text("This conversation", "section"));
        Add(ListItems(Host.Loops.List(chat.Id), session =>
        {
            var command = "/" + session.Mode.ToString().ToLowerInvariant();
            var actions = Row(ActionButton("View progress", async () =>
                await WindowActions.DialogAsync(Owner, session.Mode.ToString(), Selectable(LoopText.Progress(session)), "Close")));
            if (session.Phase == LoopPhase.AwaitingConfirmation)
                actions.Children.Add(ActionButton("Review plan", async () =>
                {
                    if (await WindowActions.DialogAsync(Owner, "Review mission plan",
                        Selectable(LoopText.Progress(session)), "Confirm and start"))
                        await _shell.RunLoopActionAsync($"/mission confirm {session.Id} --revision {session.Revision}");
                }, "primary"));
            if (session.Phase is LoopPhase.Working or LoopPhase.Verifying)
                actions.Children.Add(ActionButton("Pause", async () =>
                {
                    Host.Loops.Pause(chat.Id, session.Id);
                    await ReloadAsync("Pause requested.");
                }));
            if (session.Phase is LoopPhase.Paused or LoopPhase.Blocked or LoopPhase.Ready)
                actions.Children.Add(ActionButton("Resume", () => _shell.RunLoopActionAsync(
                    $"{command} {(session.Phase == LoopPhase.Ready ? "run" : "resume")} {session.Id}"), "primary"));
            if (session.Phase == LoopPhase.BudgetExhausted)
                actions.Children.Add(ActionButton("Extend budget", async () =>
                {
                    var iterations = Entry(session.Budget.MaxIterations.ToString());
                    var tokens = Entry(session.Budget.MaxTokens.ToString());
                    var calls = Entry(session.Budget.MaxToolCalls.ToString());
                    var seconds = Entry(((long?)session.Budget.Timeout?.TotalSeconds ?? 0).ToString());
                    var form = Stack(Text("Choose new totals for this task, including usage so far. Zero disables each optional limit."),
                        Columns(Field("Iterations", iterations), Field("Tokens", tokens)),
                        Columns(Field("Tool calls", calls), Field("Timeout in seconds", seconds)));
                    if (!await WindowActions.DialogAsync(Owner, "Extend task limits", form, "Resume")) return;
                    await _shell.RunLoopActionAsync($"{command} resume {session.Id} --max-iterations {int.Parse(Value(iterations))}" +
                        $" --max-tokens {long.Parse(Value(tokens))} --max-tool-calls {int.Parse(Value(calls))}" +
                        $" --timeout-seconds {int.Parse(Value(seconds))}");
                }));
            if (!session.IsTerminal)
                actions.Children.Add(ActionButton("Cancel", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Cancel this task?", session.Objective, "Cancel task")) return;
                    Host.Loops.Cancel(chat.Id, session.Id);
                    await ReloadAsync("Task cancelled.");
                }, "danger"));
            var progress = session.Mode == LoopMode.Mission
                ? $"{session.PassedStories}/{session.Stories.Length} stories" : $"{session.Iterations}/{session.Budget.MaxIterations} steps";
            return Card(Pair(Text(session.Mode.ToString(), "section"), Text(session.Phase.ToString(), "label")),
                Text(session.Objective, "label"), Text($"{progress} · {session.TokensUsed:N0} tokens · {session.ToolCalls:N0} calls"),
                actions);
        }, "No goals or missions in this chat yet."));
    }
}
