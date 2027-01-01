using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.Scroll;
using QwenPaw.Visual;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void ContextSettings()
    {
        var settings = ScrollOptions.Load(Host.Store, _agentId);
        var providers = Host.Store.Providers();
        var labels = new[] { "Use the active chat model" }.Concat(providers.Select(p => $"{p.Name} · {p.Model}")).ToArray();
        var selected = providers.ToList().FindIndex(p => p.Id == settings.SummaryProviderId) + 1;
        var model = Select(labels, labels[selected]);
        model.SelectedIndex = selected;
        Add(Text("Context for " + Agent.Name, "title"),
            Card(Text("Continuation summary", "section"),
                Text("Scroll sends excerpts of older messages to this model when updating a summary. " +
                    "You can turn summaries off in the chat’s Scroll panel."),
                Field("Summary model", model), Row(ActionButton("Save summary model", async () =>
                {
                    var id = model.SelectedIndex <= 0 ? null : providers[model.SelectedIndex - 1].Id;
                    var current = ScrollOptions.Load(Host.Store, _agentId);
                    (current with { SummaryProviderId = id }).Save(Host.Store, _agentId);
                    _shell.Context.Reload();
                    await ReloadAsync("Summary model saved.");
                }, "primary"), ActionButton("Scroll limits", ScrollLimitsAsync))));

        var titles = Host.ChatTitles(_agentId);
        var automatic = Toggle(Loc.Get("Titles.Enabled"), titles.Enabled);
        AutomationProperties.SetAutomationId(automatic, "AutomaticTitles");
        var timeout = Entry(titles.TimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetAutomationId(timeout, "TitleTimeout");
        Add(Card(Text(Loc.Get("Titles.Title"), "section"), automatic, Text(Loc.Get("Titles.Details"), "muted"),
            Field(Loc.Get("Titles.Timeout"), timeout), ActionButton(Loc.Get("Titles.Save"), async () =>
            {
                if (!double.TryParse(Value(timeout), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                    !double.IsFinite(seconds) || seconds is < 1 or > 600)
                    throw new ArgumentException(Loc.Get("Titles.Invalid"));
                Host.SetChatTitles(_agentId, new(automatic.IsChecked == true, seconds));
                await ReloadAsync(Loc.Get("Titles.Saved"));
            })));

        var analyze = Toggle("Allow read-only history queries", settings.EnableHistoryQueries);
        var across = Toggle("Allow recall from other local agents", settings.AllowCrossAgentRecall);
        var days = Entry(settings.HistoryRetentionDays.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetAutomationId(days, "ScrollRecallDays");
        Add(Card(Text("Recall access", "section"),
            Field("Days available to Scroll", days),
            Text("Enter 1 to 36500 days, or 0 for unlimited. This limits history searches and queries. " +
                "Your original messages, the active context and existing summaries stay available."), analyze,
            Text("Adds a SQLite query tool for the current agent’s local history in full tool mode. " +
                "Only a temporary copy is queried. The model can see the returned rows.", "muted"), across,
            Text("Wider access lets this agent explicitly search your other local agents’ conversations. " +
                "SQL queries always stay within the current agent.", "muted"),
            ActionButton("Save recall access", async () =>
            {
                if (!int.TryParse(Value(days), NumberStyles.None, CultureInfo.InvariantCulture, out var retention))
                    throw new ArgumentException("Choose 0 through 36500 days for Scroll recall.");
                var current = ScrollOptions.Load(Host.Store, _agentId);
                (current with { HistoryRetentionDays = retention, EnableHistoryQueries = analyze.IsChecked == true,
                    AllowCrossAgentRecall = across.IsChecked == true }).Save(Host.Store, _agentId);
                _shell.Context.Reload();
                await ReloadAsync("Recall access updated.");
            })));
        DecisionSettings();
        var active = _shell.VisualMode;
        var effort = Select(Enum.GetNames<VisualEffort>(), (active ?? VisualEffort.Low).ToString());
        var progress = Text("");
        var start = ActionButton("Test and enable", async () =>
        {
            if (!settings.Enabled || !Agent.ToolsEnabled || Agent.DisabledTools?.Contains("recall_history") == true)
                throw new InvalidOperationException("Enable Scroll and recall_history to use Visual Compact.");
            progress.Text = "Testing a generated image with the selected model…";
            bool ok = await _shell.EnableVisualAsync(Enum.Parse<VisualEffort>((string)effort.SelectedItem!), Token);
            await ReloadAsync(ok ? "Image challenge passed. Visual Compact is on for this session." :
                "Image challenge failed. The conversation stays in text.");
        }, "primary");
        var actions = Row(start);
        if (active != null) actions.Children.Add(ActionButton("Turn off", async () =>
        {
            _shell.DisableVisual();
            await ReloadAsync("Visual Compact disabled.");
        }, "flat"));
        Add(Card(Text("Visual Compact · Beta", "section"), Text($"{_shell.ModelLabel} · {active?.ToString() ?? "Off"}", "label"),
            Text("Render older turns as images after Scroll when that saves tokens. Higher density uses smaller type. " +
                "Models can misread images. The original conversation stays available as text."),
            Text("The test sends one generated image to the chat model. A pass enables this mode for this agent and model until you exit. Choose Tools on in chat."),
            Field("Image density", effort), actions, progress));
        if (_shell.Chat != null && Host.Runtime.LastVisualReceipt(_shell.Chat.Id) is { } result)
        {
            var detail = result.Applied
                ? $"{result.MessageCount:N0} messages · {result.ImageCount:N0} pages · about {result.SavedTokens:N0} tokens saved ({result.SavingsRatio:P0})"
                : "Kept as text · " + result.Reason.Replace('_', ' ');
            Add(Card(Text("Last visual check in this chat", "section"), Text(detail)));
        }
    }
}
