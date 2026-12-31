using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using QwenPaw.Decisions;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void DecisionSettings()
    {
        var settings = Host.DecisionModel(_agentId);
        var endpoint = Entry(settings?.BaseUrl, "http://127.0.0.1:8001");
        var model = Entry(settings?.Model, "Piccolo-4B");
        var key = Entry(settings?.KeyVariable, "Optional environment variable name");
        var compact = Toggle("Select tool excerpts before Scroll compaction", settings?.CompactionEnabled == true);
        var review = Toggle("Review workspace tool requests", settings?.ReviewEnabled == true);
        var threshold = Entry((settings?.DropThreshold ?? .1).ToString(CultureInfo.InvariantCulture));
        var preserve = Entry((settings?.PreserveRecentMessages ?? 6).ToString());
        var preview = Entry((settings?.PreviewChars ?? 300).ToString());
        var reviewSeconds = Entry((settings?.ReviewTimeoutSeconds ?? 7).ToString(CultureInfo.InvariantCulture));
        var compactSeconds = Entry((settings?.CompactionTimeoutSeconds ?? 30).ToString(CultureInfo.InvariantCulture));
        var actions = Row(ActionButton("Save decision model", async () =>
        {
            var next = (settings ?? new DecisionOptions(Value(model))) with
            {
                BaseUrl = Value(endpoint), Model = Value(model), KeyVariable = Optional(key),
                ReviewEnabled = review.IsChecked == true, CompactionEnabled = compact.IsChecked == true,
                ReviewTimeoutSeconds = double.Parse(Value(reviewSeconds), CultureInfo.InvariantCulture),
                CompactionTimeoutSeconds = double.Parse(Value(compactSeconds), CultureInfo.InvariantCulture),
                DropThreshold = double.Parse(Value(threshold), CultureInfo.InvariantCulture),
                PreserveRecentMessages = int.Parse(Value(preserve)), PreviewChars = int.Parse(Value(preview))
            };
            Host.SaveDecisionModel(_agentId, next);
            await ReloadAsync("Decision model saved.");
        }, "primary"));
        if (settings != null) actions.Children.Add(ActionButton("Disconnect", async () =>
        {
            Host.SaveDecisionModel(_agentId, null);
            await ReloadAsync("Decision model disconnected.");
        }));
        var form = Stack(Text("Use a trusted local Piccolo service that supports /v1/systemone. " +
                "It can receive chat excerpts, tool results and limited target details. " +
                "If the service is unavailable, standard Scroll continues and reviewed actions require approval."),
            Field("Loopback service", endpoint), Columns(Field("Model alias", model), Field("Key variable", key)),
            compact, review, Text("Decisions can request extra review. Required approvals always stay in effect.", "muted"),
            Columns(Field("Drop threshold (0–1)", threshold), Field("Protect recent messages", preserve)),
            Field("Tool excerpt characters", preview),
            Columns(Field("Review timeout (s)", reviewSeconds), Field("Compaction timeout (s)", compactSeconds)),
            Text("Up to 300 seconds each. CPU reviews can add minutes to every tool call.", "muted"), actions);
        Add(Card(Text("Decision model", "section"),
            Text(settings == null ? "Optional · Off" : $"{settings.Model} · " +
                $"Compaction {(settings.CompactionEnabled ? "on" : "off")} · Review {(settings.ReviewEnabled ? "on" : "off")}"),
            new Expander { Header = "Piccolo settings", Content = form, HorizontalAlignment = HorizontalAlignment.Stretch }));
    }

    private void Suggestions()
    {
        Add(Text("Proactive suggestions", "title"),
            Text("After an idle period, the chat model can suggest a follow-up in your local inbox. " +
                "It receives a short excerpt of this conversation without access to files, tools or the screen."));
        if (_shell.Chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false } chat ||
            chat.AgentId != _agentId)
        {
            Add(Card(Text("Choose a local conversation first."), ActionButton("Back to chat", () => _shell.Navigate("Chat"))));
            return;
        }
        var status = Host.Proactive.Status(_agentId, chat.Id);
        var enabled = Toggle("Enable suggestions for this chat", status.Enabled);
        var delay = Entry(status.IdleMinutes.ToString());
        var detail = status.Running ? "Checking recent activity…" :
            status.DueAt is { } due ? $"Next check after {due.LocalDateTime:g}" :
            status.LastSentAt is { } last ? $"Last suggestion · {last.LocalDateTime:g}" : "Waiting for a message";
        Add(Card(Text(chat.Name, "section"), enabled, Field("Idle time in minutes (1–1,440)", delay),
            Text(status.Enabled ? detail : "Suggestions are off.", "muted"),
            Text("One suggestion per period of inactivity. Checks use the selected model and count toward usage."),
            Row(ActionButton("Save suggestions", async () =>
            {
                Host.Proactive.Configure(_agentId, chat.Id, enabled.IsChecked == true, int.Parse(Value(delay)));
                await ReloadAsync("Suggestion settings saved.");
            }, "primary"), ActionButton("View inbox", () => _shell.Navigate("Inbox")),
                ActionButton("Refresh", () => ReloadAsync()))));
        if (Host.SuggestionError != null) Add(Text("Last background check failed · " + Host.SuggestionError));
    }
}
