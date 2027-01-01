using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Heartbeat()
    {
        var info = Host.Heartbeat(_agentId);
        var current = info == null ? new HeartbeatRule(TimeZoneId: Host.TimeZone.Id) : JobPlan.From(info.Job).Heartbeat!;
        var enabled = Toggle("Enable automatic checks", info?.Job.Enabled == true);
        var interval = Entry(current.Every, "6h");
        var zone = Entry(current.TimeZoneId, "UTC");
        var from = Entry(current.Start?.ToString("HH:mm"), "08:00");
        var until = Entry(current.End?.ToString("HH:mm"), "22:00");
        var timeout = Entry(current.TimeoutSeconds.ToString());
        string[] labels = ["Keep in local chat", "Send to inbox", "Reply to last connected channel"];
        var target = Select(labels, labels[(int)current.Target]);
        var warning = Text("The last connected channel can change. Each check can post automatically to the latest recipient. " +
            "With no connected recipient, the result stays local.");
        warning.IsVisible = target.SelectedIndex == 2;
        target.SelectionChanged += (_, _) => warning.IsVisible = target.SelectedIndex == 2;
        var state = info?.Running != null ? "Running" : info?.NextRunAt is { } next
            ? $"Next check {TimeZoneInfo.ConvertTimeBySystemTimeZoneId(next, current.TimeZoneId):g} · {current.TimeZoneId}" : "Paused";
        var workspace = Host.Workspace(_agentId);

        async Task EditAsync()
        {
            string? before;
            try { before = await workspace.ReadTextAsync("HEARTBEAT.md", Token); }
            catch (FileNotFoundException) { before = null; }
            var body = Entry(before, "Describe what to check each time.", 14);
            body.Classes.Add("code");
            if (!await WindowActions.DialogAsync(Owner, "Edit HEARTBEAT.md", body, "Save")) return;
            if (!await workspace.WriteIfUnchangedAsync("HEARTBEAT.md", body.Text ?? "", before, Token))
            {
                await PreserveAsync(body.Text, "The checklist changed. Your draft was not saved.");
                return;
            }
            await ReloadAsync("Checklist saved.");
        }

        static TimeOnly? Hour(TextBox box) => Optional(box) is { } value
            ? TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture) : null;

        var actions = Row(ActionButton("Save heartbeat", async () =>
        {
            var rule = new HeartbeatRule(Value(interval), (HeartbeatTarget)target.SelectedIndex, Value(zone),
                Hour(from), Hour(until), int.Parse(Value(timeout), CultureInfo.InvariantCulture));
            if (rule.Target == HeartbeatTarget.Last && enabled.IsChecked == true &&
                !await _shell.Actions.ConfirmAsync("Enable automatic channel replies?", warning.Text!, "Enable")) return;
            Host.SaveHeartbeat(_agentId, rule, enabled.IsChecked == true);
            await ReloadAsync("Heartbeat saved.");
        }, "primary"));
        if (info != null)
            actions.Children.Add(ActionButton("Run saved check", async () =>
            {
                var message = current.Target == HeartbeatTarget.Last ? warning.Text! : "This sends the saved checklist to the model.";
                if (!await _shell.Actions.ConfirmAsync("Run the saved heartbeat?", message, "Run now")) return;
                await Host.Scheduler.RunNowAsync(info.Job.Id, _shell.Lifetime);
                await ReloadAsync();
            }));

        Add(Pair(Text("Heartbeat", "title"), Text(state)),
            Card(Pair(Text("Checklist for " + Agent.Name, "section"), ActionButton("Edit checklist", EditAsync)),
                Text("The scheduler reads HEARTBEAT.md on each check. An empty checklist skips the model call.")),
            Card(enabled, Columns(Field("Interval or cron", interval), Field("Time zone", zone)),
                Text("Use an interval like 2h30m or a five-field cron rule like 0 9 * * 1-5."),
                Columns(Field("Active from", from), Field("Active until", until)),
                Text("Leave both hours blank for all day. Overnight windows are supported."),
                Columns(Field("Destination", target), Field("Timeout in seconds", timeout)), warning, actions));
        if (info != null)
            Add(Text("Recent checks", "section"), ListItems(Host.Scheduler.GetHistory(info.Job.Id),
                run => Card(Text($"{run.StartedAt.LocalDateTime:g} · {run.Status}", "label"),
                    Text(run.Error ?? run.Trigger.ToString())), "No checks yet."));
    }
}
