using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Inbox;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private int _inboxOffset;
    private readonly Stack<string?> _taskPages = new();
    private string? _taskCursor;

    private void Inbox()
    {
        var inbox = Host.Inbox;
        Add(Pair(Text(Agent.Name + "’s inbox", "title"), Row(ActionButton("Refresh", () => ReloadAsync()),
            ActionButton("New task", SubmitTaskAsync, "primary"))));
        var calls = Loc.Get("ToolCalls.Heading");
        var section = Tabs("All", "Unread", "Tasks", "Notifications", calls);
        if (section == calls)
        {
            ActiveTools();
            return;
        }
        if (section == "Tasks")
        {
            var tasks = inbox.Tasks(_agentId, limit: 20, cursor: _taskCursor);
            Add(ListItems(tasks.Tasks, TaskCard, "No background tasks yet."));
            if (_taskPages.Count > 0) Add(ActionButton("Previous tasks", async () =>
            {
                _taskCursor = _taskPages.Pop();
                await LoadAsync();
            }));
            if (tasks.NextCursor != null) Add(ActionButton("More tasks", async () =>
            {
                _taskPages.Push(_taskCursor);
                _taskCursor = tasks.NextCursor;
                await LoadAsync();
            }));
            return;
        }
        if (section == "Notifications")
        {
            Add(ListItems(inbox.Notifications(_agentId), note => Card(Text(note.Title, "section"),
                Text($"{note.Category} · {note.CreatedAt.LocalDateTime:g}"), Selectable(note.Body)), "No notifications."));
            return;
        }
        var page = inbox.Query(_agentId, section == "Unread", limit: 20, offset: _inboxOffset);
        if (_inboxOffset > 0 && page.Events.Count == 0)
        {
            _inboxOffset = 0;
            page = inbox.Query(_agentId, section == "Unread", limit: 20);
        }
        var mark = ActionButton("Mark all as read", async () =>
        {
            inbox.MarkAllRead(_agentId);
            _inboxOffset = 0;
            await ReloadAsync();
        }, "flat");
        mark.IsEnabled = page.UnreadCount > 0;
        Add(Pair(Text($"{page.UnreadCount} unread · {page.Total} events", "label"), mark),
            ListItems(page.Events, EventCard, section == "Unread" ? "You’re all caught up." :
                "Scheduled runs, task updates and tool requests will appear here."));
        if (_inboxOffset > 0 || _inboxOffset + 20 < page.Total)
        {
            var previous = ActionButton("Previous", async () => { _inboxOffset -= 20; await LoadAsync(); });
            var next = ActionButton("Next", async () => { _inboxOffset += 20; await LoadAsync(); });
            previous.IsEnabled = _inboxOffset > 0;
            next.IsEnabled = _inboxOffset + 20 < page.Total;
            Add(Row(previous, next));
        }
    }

    private Control EventCard(InboxMessage item)
    {
        var actions = Row();
        if (!item.Read) actions.Children.Add(ActionButton("Mark read", async () =>
        {
            Host.Inbox.MarkRead(_agentId, [item.Id]);
            await ReloadAsync();
        }));
        if (item.SessionId is { } session && Host.Store.Chats(_agentId, true)
            .FirstOrDefault(c => c.SessionId == session && (item.RunId == null ||
                Host.Store.Runs(c.Id).Any(run => run.Id == item.RunId))) is { } chat)
            actions.Children.Add(ActionButton(item.Decision?.State == DecisionState.Pending ? "Review in chat" : "Open chat",
                () => _shell.SelectChat(chat)));
        if (item.RunId is { } runId) actions.Children.Add(ActionButton("Trace", async () =>
        {
            var trace = Host.Inbox.GetTrace(_agentId, runId);
            if (trace == null) { _shell.Report("No trace has been saved for this run.", false); return; }
            await WindowActions.DialogAsync(Owner, "Run trace",
                ListItems(trace.Events, row => Stack(Text($"{row.Event.Role} · {row.At.LocalDateTime:T}", "label"),
                    Selectable(EvictionIndex.VisibleText(row.Event))), trace.Error ?? "No events."), "Close");
        }, "flat"));
        actions.Children.Add(ActionButton("Delete", async () =>
        {
            if (!await _shell.Actions.ConfirmAsync("Delete event?", item.Title, "Delete")) return;
            Host.Inbox.Delete(_agentId, item.Id);
            await ReloadAsync();
        }, "danger"));
        return Card(Text((item.Read ? "" : "●  ") + item.Title, "section"),
            Text($"{item.SourceType} · {item.Decision?.State.ToString() ?? item.Status} · {item.CreatedAt.LocalDateTime:g}"),
            Selectable(item.Body), actions);
    }

    private Control TaskCard(TaskRecord task)
    {
        var actions = Row();
        if (Host.Store.GetChat(task.TargetChatId) is { } target && target.AgentId == task.TargetAgentId)
        {
            actions.Children.Add(ActionButton("Open chat", () => _shell.SelectChat(target)));
            if (task.State != TaskState.Running && ToolOffloads.IsTool(task))
                actions.Children.Add(ActionButton("View output", async () =>
                {
                    var result = Host.Offloads.ReadResult(target, task.TaskId);
                    var preview = TextBounds.Clip(result, 32_000);
                    await WindowActions.DialogAsync(Owner, task.Title, Stack(
                        Selectable(preview.Length < result.Length ? preview + "\n… Preview shortened." : preview, true),
                        ActionButton("Save full output", () => _shell.Actions.SaveAsync("tool-output.md", result))), "Close");
                }));
        }
        if (task.State == TaskState.Running) actions.Children.Add(ActionButton("Cancel task", async () =>
        {
            await Host.Tasks.CancelAsync(_agentId, task.CallerSessionId, task.TaskId, cancellationToken: Token);
            await ReloadAsync();
        }, "danger"));
        return Card(Text(task.Title, "section"), Text($"{task.TargetAgentId} · {task.State} · {task.CreatedAt.LocalDateTime:g}"),
            Selectable(task.Error ?? task.ResultSummary ?? ""), actions);
    }

    private async Task SubmitTaskAsync()
    {
        var agent = Select(_shell.Agents.Select(a => a.Id), _agentId);
        var task = Entry(hint: "Describe the task", lines: 6);
        var fork = Toggle("Copy recent conversation into the worker chat", false);
        var tools = Entry(null, "read_file, get_current_time");
        var skills = Entry(null, "Comma-separated skill names");
        var restrict = Toggle("Limit the worker to selected tools", false);
        tools.IsEnabled = false;
        restrict.IsCheckedChanged += (_, _) => tools.IsEnabled = restrict.IsChecked == true;
        var options = Stack(fork, restrict, Field("Allowed tool IDs", tools), Field("Optional skill selection", skills));
        agent.SelectionChanged += (_, _) => options.IsVisible = (string)agent.SelectedItem! == _agentId;
        if (!await WindowActions.DialogAsync(Owner, "New background task",
            Stack(Field("Run with agent", agent), Field("Instructions", task), options,
                Text("The agent runs in its own chat. Actions that require approval are denied.")), "Start task")) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(Value(task));
        var caller = _shell.Chat is { Archived: false } chat ? chat : Host.CreateChat(_agentId, "Background tasks");
        var target = (string)agent.SelectedItem!;
        if (target == _agentId)
            Host.Teams.Spawn(caller.Id, new(Value(task), fork.IsChecked == true,
                AllowedTools: restrict.IsChecked == true ? Values(tools) : null,
                Skills: Optional(skills) == null ? null : Values(skills)));
        else Host.Teams.Submit(caller.Id, new(target, Value(task), NotifyUser: true));
        _tab = "Tasks";
        _taskPages.Clear();
        _taskCursor = null;
        await ReloadAsync("Task started.");
    }

    private void Schedules()
    {
        var tab = Tabs("Scheduled tasks", "Heartbeat", "Proactive", "Memory tasks");
        if (tab == "Memory tasks")
        {
            MemorySchedules();
            return;
        }
        if (tab == "Proactive")
        {
            Suggestions();
            return;
        }
        if (tab == "Heartbeat")
        {
            Heartbeat();
            return;
        }
        Add(Pair(Text("Scheduled tasks", "title"), Row(ActionButton("Time zone", TimeZoneAsync),
            ActionButton("Refresh", () => ReloadAsync()),
            ActionButton("New schedule", () => EditScheduleAsync(null), "primary"))),
            Text("Tasks run while the scheduler is active. Each schedule has its own chat and reports to the inbox."),
            Text("Default time zone · " + Host.TimeZone.Id, "label"));
        Add(ListItems(Host.Jobs(_agentId), info =>
        {
            var job = info.Job;
            var plan = JobPlan.From(job);
            var clock = TimeZoneInfo.FindSystemTimeZoneById(job.Schedule.TimeZoneId);
            var rule = job.Schedule.RunAt is { } at ? $"{TimeZoneInfo.ConvertTime(at, clock):g} · {clock.Id}"
                : $"{job.Schedule.Expression} · {job.Schedule.TimeZoneId}";
            var status = info.Running != null ? "Running" : !job.Enabled ? "Paused" :
                info.NextRunAt is { } next ? $"Next run {TimeZoneInfo.ConvertTime(next, clock):g}" : "Finished";
            var run = ActionButton("Run now", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Run task now?", plan.Prompt, "Run now")) return;
                await Host.Scheduler.RunNowAsync(job.Id, _shell.Lifetime);
                await ReloadAsync();
            });
            run.IsEnabled = info.Running == null;
            return Card(Pair(Text(plan.Title, "section"), Text(status, "label")), Text($"{rule} · {job.TimeoutSeconds}s timeout"),
                Selectable(plan.Prompt), Row(run, ActionButton("Edit", () => EditScheduleAsync(job)),
                    ActionButton(job.Enabled ? "Pause" : "Resume", async () =>
                    {
                        if (job.Enabled) Host.Scheduler.Pause(job.Id);
                        else Host.Scheduler.Resume(job.Id);
                        await ReloadAsync();
                    }),
                    ActionButton("History", () => WindowActions.DialogAsync(Owner, "Run history",
                        ListItems(Host.Scheduler.GetHistory(job.Id), item => Stack(Text($"{item.StartedAt.LocalDateTime:g} · " +
                            $"{item.Trigger} · {item.Status}", "label"), Text(item.Error ?? "")), "No runs yet."), "Close"), "flat"),
                    ActionButton("Delete", async () =>
                    {
                        if (!await _shell.Actions.ConfirmAsync("Delete schedule?", plan.Title, "Delete")) return;
                        Host.Scheduler.Delete(job.Id);
                        await ReloadAsync();
                    }, "danger")));
        }, "Create a schedule for a recurring check or a one-time task."));
    }

    private async Task EditScheduleAsync(ScheduledJob? existing)
    {
        var plan = existing == null ? null : JobPlan.From(existing);
        var schedule = existing?.Schedule;
        var title = Entry(plan?.Title);
        var instructions = Entry(plan?.Prompt, lines: 4);
        var type = Select(["Cron", "Date and time"], schedule?.RunAt == null ? "Cron" : "Date and time");
        var cron = Entry(schedule?.Expression ?? "0 9 * * 1-5");
        var zone = Entry(schedule?.TimeZoneId ?? Host.TimeZone.Id);
        var runAt = Entry(TimeZoneInfo.ConvertTime(schedule?.RunAt ?? DateTimeOffset.UtcNow.AddHours(1),
            TimeZoneInfo.FindSystemTimeZoneById(Value(zone))).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        var interval = Entry(schedule?.RepeatEveryDays?.ToString(), "Once");
        var count = Entry(schedule?.RepeatCount?.ToString(), "No limit");
        var until = Entry(schedule?.RepeatUntil?.ToString("O"), "Optional alternative to repeat count");
        var recurring = Field("Cron expression", cron);
        var dated = Stack(Field("Start with UTC offset", runAt), Columns(Field("Every N days", interval),
            Field("Total runs", count)), Field("Repeat until", until));
        var timeout = Entry((existing?.TimeoutSeconds ?? 600).ToString());
        var enabled = Toggle("Enabled", existing?.Enabled ?? true);
        void SetForm()
        {
            recurring.IsVisible = (string)type.SelectedItem! == "Cron";
            dated.IsVisible = !recurring.IsVisible;
        }
        SetForm();
        type.SelectionChanged += (_, _) => SetForm();
        if (!await WindowActions.DialogAsync(Owner, existing == null ? "New schedule" : "Edit schedule",
            Stack(Field("Name", title), Field("Prompt", instructions), Field("Schedule", type), Field("Time zone", zone), recurring, dated,
                Columns(Field("Timeout in seconds", timeout), enabled)), "Save")) return;
        var rule = recurring.IsVisible ? JobSchedule.Cron(Value(cron), Value(zone))
            : JobSchedule.OnceInZone(Value(runAt), Value(zone),
                Optional(interval) is { } days ? int.Parse(days) : null,
                Optional(count) is { } total ? int.Parse(total) : null,
                Optional(until));
        Host.SaveJob(new(_agentId, Value(title), Value(instructions)), rule, existing?.Id,
            enabled.IsChecked == true, int.Parse(Value(timeout)));
        await ReloadAsync("Schedule saved.");
    }
}
