using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using QwenPaw.Decisions;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void DecisionSettings()
    {
        var settings = Host.DecisionModel(_agentId);
        var local = Host.Models;
        var managed = Toggle("Use the managed Piccolo 4B model", settings is { BaseUrl: null });
        managed.IsEnabled = local.IsPiccoloReady || managed.IsChecked == true;
        var endpoint = Entry(settings?.BaseUrl, "http://127.0.0.1:8001");
        var model = Entry(settings?.BaseUrl != null ? settings.Model : null, "Piccolo-4B");
        var key = Entry(settings?.KeyVariable, "Optional environment variable name");
        var external = Stack(Field("Loopback service", endpoint),
            Columns(Field("Model alias", model), Field("Key variable", key)));
        external.IsVisible = managed.IsChecked != true;
        var compact = Toggle("Select tool excerpts before Scroll compaction", settings?.CompactionEnabled == true);
        var review = Toggle("Review workspace tool requests", settings?.ReviewEnabled == true);
        var threshold = Entry((settings?.DropThreshold ?? .1).ToString(CultureInfo.InvariantCulture));
        var preserve = Entry((settings?.PreserveRecentMessages ?? 6).ToString());
        var preview = Entry((settings?.PreviewChars ?? 300).ToString());
        var reviewSeconds = Entry((settings?.ReviewTimeoutSeconds ?? 7).ToString(CultureInfo.InvariantCulture));
        var compactSeconds = Entry((settings?.CompactionTimeoutSeconds ?? 30).ToString(CultureInfo.InvariantCulture));
        managed.IsCheckedChanged += (_, _) =>
        {
            external.IsVisible = managed.IsChecked != true;
            compact.IsChecked = review.IsChecked = false;
            reviewSeconds.Text = external.IsVisible ? "7" : "300";
            compactSeconds.Text = external.IsVisible ? "30" : "300";
        };
        var actions = Row(ActionButton("Save decision model", async () =>
        {
            var route = managed.IsChecked == true ? PawHost.ManagedDecisionDefaults :
                new DecisionOptions(Value(model), Value(endpoint), Optional(key));
            var next = route with
            {
                ReviewEnabled = review.IsChecked == true, CompactionEnabled = compact.IsChecked == true,
                ReviewTimeoutSeconds = double.Parse(Value(reviewSeconds), CultureInfo.InvariantCulture),
                CompactionTimeoutSeconds = double.Parse(Value(compactSeconds), CultureInfo.InvariantCulture),
                DropThreshold = double.Parse(Value(threshold), CultureInfo.InvariantCulture),
                PreserveRecentMessages = int.Parse(Value(preserve)), PreviewChars = int.Parse(Value(preview))
            };
            Host.SaveDecisionModel(_agentId, next);
            await ReloadAsync("Decision model saved.");
        }, "primary"));
        var probe = Stack();
        if (settings != null) DecisionProbe(probe, settings);
        if (settings != null) actions.Children.Add(ActionButton("Disconnect", async () =>
        {
            Host.SaveDecisionModel(_agentId, null);
            await ReloadAsync("Decision model disconnected.");
        }));
        var install = Stack();
        if (!local.IsPiccoloReady && local.Piccolo.IsSupported && !local.HasCustomPiccolo)
            install.Children.Add(ModelDownload("Piccolo 4B", local.Piccolo.DownloadSize, local.Piccolo.InstallAsync));
        else if (!local.IsPiccoloReady)
            install.Children.Add(Text("Managed Piccolo is unavailable. Check your model paths or choose a loopback service."));
        var form = Stack(Text("Use managed Piccolo or a trusted local service that supports /v1/systemone. " +
                "It can receive chat excerpts, tool results and limited target details. " +
                "If the service is unavailable, standard Scroll continues and reviewed actions require approval."),
            install, managed, external,
            compact, review, Text("Decisions can request extra review. Required approvals always stay in effect.", "muted"),
            Columns(Field("Drop threshold (0–1)", threshold), Field("Protect recent messages", preserve)),
            Field("Tool excerpt characters", preview),
            Columns(Field("Review timeout (s)", reviewSeconds), Field("Compaction timeout (s)", compactSeconds)),
            Text("Up to 300 seconds each. CPU reviews can add minutes to every tool call.", "muted"), actions, probe);
        Add(Card(Text("Decision model", "section"),
            Text(settings == null ? "Optional · Off" : $"{settings.Model} · " +
                $"Compaction {(settings.CompactionEnabled ? "on" : "off")} · Review {(settings.ReviewEnabled ? "on" : "off")}"),
            new Expander { Header = "Piccolo settings", Content = form, HorizontalAlignment = HorizontalAlignment.Stretch }));
    }

    private void DecisionProbe(StackPanel panel, DecisionOptions settings)
    {
        CancellationTokenSource? active = null;
        var status = Text("Test the saved service with a synthetic file-read request. No files are opened.");
        var cancel = ActionButton("Cancel test", () => active?.Cancel());
        cancel.IsVisible = false;
        var stop = ActionButton("Unload Piccolo", async () =>
        {
            await Host.Models.StopPiccoloAsync(Token);
            status.Text = "Piccolo was unloaded. The next request will start it again.";
        });
        stop.IsVisible = settings.BaseUrl == null;
        var run = ActionButton("Test saved model", async () =>
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
            active = source;
            var timer = Stopwatch.StartNew();
            stop.IsEnabled = false;
            cancel.IsVisible = true;
            status.Text = "Testing a synthetic request…";
            try
            {
                var result = await Host.TestDecisionAsync(_agentId, source.Token);
                status.Text = result.Status == DecisionStatus.Completed
                    ? $"Review complete · {result.Impact} · {result.Usage?.InputTokens} tokens · {timer.Elapsed.TotalSeconds:F1} s"
                    : $"{result.Status} · Check the saved service, model files and timeout.";
            }
            finally
            {
                if (source.IsCancellationRequested) status.Text = "Test cancelled.";
                active = null;
                cancel.IsVisible = false;
                stop.IsEnabled = true;
            }
        });
        panel.Children.Add(status);
        panel.Children.Add(Row(run, cancel, stop));
        panel.DetachedFromVisualTree += (_, _) => active?.Cancel();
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
