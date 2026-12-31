# Agent Kanban

`KanbanService` ports the bundled Agent Kanban board to the native profile. Construct one instance per host from the same `PawStore`, `PawRuntime` and `BackgroundTasks`. The board spans agents in one local profile. A host exposing it to remote callers must first authorize profile-wide access.

## Workflow

| Column | Meaning | Actions |
| --- | --- | --- |
| Backlog | Planning or stopped work | Edit the card, assign an agent or queue it |
| Todo | Assigned and queued | Schedule, run now, change the assignment or return to planning |
| InProgress | One background attempt owns the card | Inspect progress, decide a specific tool request or cancel |
| Review | The worker finished the task | Accept the result, return the card to planning or queue another attempt |
| Done | A person accepted the result | Reopen for review or move back to planning |

`Create(title, description, assignee, dueAt, language)` starts an unassigned card in Backlog and an assigned card in Todo. Use `Edit`, `Assign`, `Schedule` and `Move` to update cards. Unassigning a card clears its schedule. A schedule uses an absolute `DateTimeOffset`. English and Chinese task prompts are supported. Other languages fall back to English.

Use `List()`, `Get(id)`, `Columns()` and `Agents()` for task and agent views. Columns always contains all five states. An agent lane includes its running card, queue and complete assignment list. Missing agents are marked unavailable. An unassigned lane keeps planning work visible. Supply the displayed `Revision` as `expectedRevision` on edits and actions to reject stale views. A missing card raises `KeyNotFoundException`.

Only dispatch creates an InProgress card. Only successful task completion enters Review from active work. A reviewer's `Move(id, KanbanColumn.Done, revision)` records acceptance. A failed or timed-out task stays in Todo with an error and is excluded from automatic dispatch. Inspect prior effects before explicitly retrying with `Run` or requeueing with `Move(id, KanbanColumn.Todo, revision)`.

## Dispatch

Opening the board and creating, assigning or importing a card never starts a scheduler. Automatic dispatch defaults to off for each host instance. It cannot be enabled through a stored setting, task description or imported board.

- An explicit `Run(id, expectedRevision)` authorizes just that card to start now, including a future-dated card. If the assigned agent is busy, the card stays queued. Manual dispatch leaves automatic dispatch unchanged.
- After a person opts in, call `EnableDispatch()`. `DispatchDue(maxAgents, cancellationToken)` makes one pass. Each pass picks the oldest due card per available agent. The default cap is four simultaneous board agents.
- `RunSchedulerAsync(interval, maxAgents, cancellationToken)` makes an immediate pass and then polls every 30 seconds by default. It stays idle until enabled. Only one scheduler may run per service instance.
- `DisableDispatch()` prevents new scheduled starts from this host. Existing tasks continue. Cancel and await the scheduler before disposing its shared task service and runtime.
- `CancelAsync(id, cancellationToken, expectedRevision)` stops the current attempt and returns the card to Backlog. A remote owner observes cancellation through the inbox. The dispatcher waits for that provider to stop before starting another assignment for the agent.

## Progress and permissions

`Progress(id)` reads a snapshot. `WatchAsync(id, cancellationToken)` streams changed snapshots for one attempt and ends after the attempt leaves InProgress. A different host sees persisted progress. Live tool approval belongs to the originating runtime.

Display the exact tool name, arguments, warning and expiry from `Progress(id).Approval` or `Approvals()`. Only a human decision should call `Decide(id, approval, approved)`. The card, current task, local runtime, run ID and complete request must match. A stale, altered, remote or repeated approval cannot authorize work. The runtime keeps its normal workspace and tool policies. Kanban disables delegation through the background-task service.

`Result(id)` reads the last attempt. `Result(id, taskId)` selects an earlier attempt from the same card. The service reads only the owned run and strips partial messages, private reasoning, hidden Scroll headlines and model thought signatures. A new attempt starts with a new chat, including after reassignment. `Delete(id, expectedRevision)` requires inactive work and removes dedicated chats. A chat reused for another run is preserved. Inbox events follow the inbox retention policy.

## Persistence and recovery

The native board is stored under `kanban:board:v1` in the profile database. A current-user mutex spans OS terminal sessions and protects short board transactions. The service saves a unique attempt and session key before submitting work. A second host reconciles an accepted submission through that key even if the original process died before recording its task ID. The background-task journal supplies live ownership and restart recovery. A terminal run in the conversation store can restore completed work after the inbox record expires. Uncertain work is held for inspection. Recovery never submits a task.

For migration, read the bundled app's `data/issues.json` as UTF-8. Call `PreviewUpstream(json)`, show the returned cards for review and call `Import(preview)` on the same snapshot. The preview accepts up to 2,000 issues and 4,194,304 characters. Existing IDs are preserved. Imported queued and in-progress issues remain held until explicitly reviewed and requeued. Prior sessions, run IDs, tool approvals and executable settings are ignored. Legacy issues without language metadata preserve the upstream Chinese default.

## Offline verification

Run `dotnet test tests/QwenPaw.Kanban.Tests -c Release` from the dotnet directory. Tests use isolated profiles, the real native runtime, inbox and workspace policies, and a scripted offline provider.
