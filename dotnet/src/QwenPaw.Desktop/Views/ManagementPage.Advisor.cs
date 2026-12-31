using Avalonia.Controls;
using Avalonia.Layout;
using QwenPaw.Advisor;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Control AdvisorSettings()
    {
        const string useChat = "Chat model";
        var config = Host.Advice(_agentId);
        var triggers = config.Intervention;
        var models = Host.Store.Providers().Select(p => p.Id).Prepend(useChat).ToArray();
        var enabled = Toggle("Enable Advisor", config.Enabled);
        var advisor = Select(models, config.AdvisorProviderId ?? useChat);
        var worker = Select(models, config.WorkerProviderId ?? useChat);
        var thinking = Select(["inherit", "off", "low", "medium", "high"], config.AdvisorThinking);
        var plan = Toggle("Start with a plan", config.PlanEnabled);
        var followup = Toggle("Review failed steps", config.FollowupEnabled);
        var consult = Toggle("Allow worker questions", config.OnDemandEnabled);
        var limit = Entry(config.MaxConsults.ToString());
        var recent = Entry(config.RecentMessages.ToString());
        var timeout = Entry(config.TimeoutSeconds.ToString());
        var consecutive = Entry(triggers.ConsecutiveFailures.ToString());
        var size = Entry(triggers.WindowSize.ToString());
        var failures = Entry(triggers.WindowFailures.ToString());
        var cooldown = Entry(triggers.CooldownSteps.ToString());
        var max = Entry(triggers.MaxInterventions.ToString());
        var details = Stack(enabled, Columns(Field("Advisor model", advisor), Field("Worker model", worker)),
            Row(plan, followup, consult),
            Columns(Field("Advisor thinking", thinking), Field("Timeout in seconds (1–600)", timeout)),
            Columns(Field("Questions per chat (0–256)", limit), Field("Recent messages (1–200)", recent)),
            new Expander
            {
                Header = "When to intervene", HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = Stack(Field("Consecutive failures", consecutive),
                    Columns(Field("Steps to check", size), Field("Failures in those steps", failures)),
                    Columns(Field("Cooldown in steps", cooldown), Field("Interventions per turn (0–128)", max)))
            },
            Text("The advisor receives your task, tool descriptions, allowed file names and ADVISOR.md. " +
                "Reviews can include recent chat and tool results. The advisor cannot call tools. " +
                "Each request uses the selected provider. Saving ends active advisor sessions.", "muted"),
            ActionButton("Save Advisor settings", async () =>
            {
                if (Host.Runtime.Active.Any(r => Host.Chat(r.Snapshot.Info.ChatId).AgentId == _agentId))
                    throw new InvalidOperationException("Wait for this agent to finish before changing Advisor settings.");
                static string? Id(ComboBox box) => box.SelectedItem switch
                {
                    useChat => null, string id => id, _ => throw new InvalidOperationException("Choose both models.")
                };
                Host.SaveAdvice(_agentId, new AdvisorOptions(enabled.IsChecked == true, plan.IsChecked == true,
                    followup.IsChecked == true, consult.IsChecked == true, int.Parse(Value(limit)), int.Parse(Value(recent)),
                    new(int.Parse(Value(consecutive)), int.Parse(Value(size)), int.Parse(Value(failures)),
                        int.Parse(Value(cooldown)), int.Parse(Value(max))),
                    Id(advisor), Id(worker), (string)thinking.SelectedItem!, int.Parse(Value(timeout))));
                await ReloadAsync("Advisor settings saved.");
            }, "primary"));
        var actions = Row();
        if (Host.ActiveAdvisor(_shell.Chat) is { } active)
        {
            actions.Children.Add(ActionButton("View advice", async () =>
            {
                var history = active.Transcript.Exchanges.Select(e => $"{e.Purpose} · {e.Verdict}\n{e.Text}");
                await WindowActions.DialogAsync(Owner, "Advisor transcript", Selectable(string.Join("\n\n", history)), "Close");
            }));
            actions.Children.Add(ActionButton("Turn off for this chat", async () =>
            {
                Host.AdvisorCommand(_shell.Chat!, "off");
                await ReloadAsync("Advisor is off for this chat.");
            }));
        }
        else if (config.Enabled) actions.Children.Add(ActionButton("Ask with Advisor", () => _shell.PrepareMode("advisor")));
        return Card(Pair(Text("Advisor", "section"), actions),
            Text(config.Enabled ? $"Plan with {config.AdvisorProviderId ?? useChat} · Work with {config.WorkerProviderId ?? useChat}" :
                "Choose a separate planning model to guide a worker during a chat."),
            new Expander { Header = "Advisor settings", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch });
    }
}
