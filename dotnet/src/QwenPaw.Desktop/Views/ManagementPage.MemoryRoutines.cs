using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Memory;
using QwenPaw.Scheduling;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private static string RoutineDescription(MemoryRoutineKind kind) => kind switch
    {
        MemoryRoutineKind.Dream => "Consolidate recent local notes into digest topics and preserve their sources.",
        MemoryRoutineKind.Papers => "Read the public Hugging Face rankings and download up to three arXiv papers. " +
            "Store the PDFs, reading notes and a daily brief in this workspace.",
        _ => "Read public CLS news and save a Chinese-language report with source links in today’s Shanghai folder."
    };

    private void MemorySchedules()
    {
        Add(Pair(Text("Memory tasks", "title"), ActionButton("Refresh", () => ReloadAsync())),
            Text("Tasks run while the scheduler is active. Each result goes to your local inbox."));
        foreach (var kind in Enum.GetValues<MemoryRoutineKind>())
        {
            var info = Host.MemorySchedule(_agentId, kind);
            var routine = info == null ? new(kind, new AutoResourceOptions()) : JobPlan.From(info.Job).Memory!;
            var state = info == null ? "Not scheduled" : info.Running != null ? "Running"
                : !info.Job.Enabled ? "Paused" : info.NextRunAt is { } next
                    ? $"Next · {TimeZoneInfo.ConvertTimeBySystemTimeZoneId(next, info.Job.Schedule.TimeZoneId):g}" : "Finished";
            var detail = Stack(Pair(Text(routine.Name, "section"), Text(state)), Text(RoutineDescription(kind)));
            var actions = Row(ActionButton(info == null ? "Set schedule" : "Edit schedule",
                () => EditMemoryRoutineAsync(kind, true), info == null ? "primary" : null));
            if (info != null)
            {
                detail.Children.Add(Text($"{info.Job.Schedule.Expression} · {info.Job.Schedule.TimeZoneId} · " +
                    (routine.Options.UseSummarizer ? "Uses the agent’s model" : "Local processing")));
                if (info.LastRun is { } last)
                    detail.Children.Add(Text($"Last run · {TimeZoneInfo.ConvertTimeBySystemTimeZoneId(last.StartedAt, info.Job.Schedule.TimeZoneId):g} · {last.Status} {last.Error}"));
                actions.Children.Add(ActionButton(info.Job.Enabled ? "Pause" : "Resume", async () =>
                {
                    if (info.Job.Enabled) Host.Scheduler.Pause(info.Job.Id);
                    else Host.Scheduler.Resume(info.Job.Id);
                    await ReloadAsync();
                }));
                actions.Children.Add(ActionButton("Run now", async () =>
                {
                    var model = routine.Options.UseSummarizer ? " Send excerpts to the agent’s current model." : "";
                    if (!await _shell.Actions.ConfirmAsync("Run " + routine.Name + "?", RoutineDescription(kind) + model, "Run now")) return;
                    await Host.Scheduler.RunNowAsync(info.Job.Id, Token);
                    await ReloadAsync();
                }));
                actions.Children.Add(ActionButton("Remove", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Remove this schedule?", "Saved notes and digests will remain.", "Remove")) return;
                    Host.Scheduler.Delete(info.Job.Id);
                    await ReloadAsync();
                }, "danger"));
                actions.IsEnabled = info.Running == null;
            }
            detail.Children.Add(actions);
            Add(Card(detail));
        }
    }

    private async Task EditMemoryRoutineAsync(MemoryRoutineKind kind, bool scheduled)
    {
        var info = scheduled ? Host.MemorySchedule(_agentId, kind) : null;
        var current = info == null ? new(kind, new AutoResourceOptions()) : JobPlan.From(info.Job).Memory!;
        var options = current.Options;
        var body = Stack(Text(RoutineDescription(kind)));
        var topics = Entry(options.Topics, "Optional, separated by commas");
        var hint = Entry(current.Hint, "Optional focus");
        var hours = Entry(options.WindowHours.ToString(CultureInfo.InvariantCulture));
        var days = Entry(options.HistoryDays.ToString());
        var weekly = Entry(options.WeeklyWeight.ToString(CultureInfo.InvariantCulture));
        var mirror = Toggle("Use the Hugging Face mirror for rankings", options.UseHfMirror);
        var force = Toggle("Refresh even if a report already exists", false);
        var model = Toggle("Use the agent’s model for summaries", options.UseSummarizer);
        var expression = Entry(info?.Job.Schedule.Expression ?? (kind == MemoryRoutineKind.Dream ? "0 2 * * *" : "0 8 * * *"));
        var zone = Entry(info?.Job.Schedule.TimeZoneId ?? Host.TimeZone.Id);
        var enabled = Toggle("Enable this schedule", info?.Job.Enabled == true);
        if (scheduled)
        {
            body.Children.Add(Columns(Field("Cron expression", expression), Field("Time zone", zone)));
            body.Children.Add(enabled);
        }
        if (kind == MemoryRoutineKind.Dream) body.Children.Add(Field("Focus", hint));
        else
        {
            body.Children.Add(Field("Topics", topics));
            if (kind == MemoryRoutineKind.Papers)
            {
                body.Children.Add(Columns(Field("History days", days), Field("Weekly weight", weekly)));
                body.Children.Add(mirror);
            }
            else body.Children.Add(Columns(Field("History days", days), Field("News window (hours)", hours)));
            if (!scheduled) body.Children.Add(force);
        }
        body.Children.Add(model);
        body.Children.Add(Text(kind == MemoryRoutineKind.Dream
            ? "Model summaries send excerpts of recent notes and potential matches to the selected provider."
            : "Model summaries send excerpts of unverified public material to the selected provider. Leave unchecked for local excerpts."));
        MemoryRoutine? next = null;
        if (!await WindowActions.DialogAsync(Owner, current.Name, body, scheduled ? "Save schedule" : "Download and import",
            validate: () =>
            {
                next = new(kind, new(true, Value(topics), force.IsChecked == true, mirror.IsChecked == true,
                    int.Parse(Value(days)), double.Parse(Value(weekly), CultureInfo.InvariantCulture),
                    double.Parse(Value(hours), CultureInfo.InvariantCulture), model.IsChecked == true), Optional(hint));
                next.Validate();
                if (scheduled)
                    Host.SaveMemorySchedule(_agentId, next, JobSchedule.Cron(Value(expression), Value(zone)), enabled.IsChecked == true);
            })) return;
        if (scheduled)
        {
            await ReloadAsync(enabled.IsChecked == true ? "Memory schedule enabled." : "Memory schedule saved and paused.");
            return;
        }
        _shell.Report("Retrieving sources… Leave this page to cancel.", false);
        var report = await Host.RunMemoryAsync(_agentId, next!, token: Token);
        Token.ThrowIfCancellationRequested();
        await WindowActions.DialogAsync(Owner, current.Name, Stack(Text(report.Summary),
            ResourceEvidenceList(report.Evidence)), "Close");
        await ReloadAsync(report.Summary);
    }

    private Control ResourceEvidenceList(IReadOnlyList<ResourceEvidence> items) => ListItems(items,
        item => Card(Text(item.Title, "label"), Selectable(item.SourceUrl), Text(item.NotePath),
            Selectable(item.Sha256, true)), "No new source material.", size: 10);
}
