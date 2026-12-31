# Inbox and background tasks

Open `InboxStore(profileRoot)` alongside the conversation store, then construct `BackgroundTasks(inbox, store, runtime)`. Dispose the task service before the runtime and close both stores last. Each profile keeps a private SQLite journal in `inbox.db`. It is separate from the conversation database snapshot. Include both databases in a full profile backup while the host is stopped.

## Inbox

- `Publish(new InboxMessage(...))` records an event and publishes eligible local notifications in one transaction. `Query` returns the page, total and unread count after agent and source filtering. `MarkRead`, `MarkAllRead` and `MarkSenderRead` are scoped to one agent.
- `Notifications` is a repeatable five-minute snapshot bounded to 500 entries. Successful empty heartbeats remain in history without raising a notice. Inbox history retains 5,000 events and protects pending requests from eviction.
- `RequestApproval` journals the exact live request. `BackgroundTasks.Decide` checks the originating runtime before delivering the action and recording its outcome. `ResolveDecision` only journals an outcome from another trusted handler. Marking an item read never grants permission. Expired and repeated decisions cannot authorize work.
- `SaveTrace` accepts completed Core messages. Snapshots sharing an ID retain their first position. Display history omits system prompts, partial text, private reasoning and assistant headline markers. Removing the last event pointing to a trace releases that trace for its agent.

## Tasks

`Submit(callerChatId, targetChatId, prompt, ...)` runs a turn through the shared runtime. Ownership comes from stored chats. The default timeout is one hour. Enable user notification explicitly for top-level work. Nested work inherits parent and root IDs and reports through the parent. A retry with the same agent, caller session and client request ID returns the existing task. The task service keeps a per-worker file lease so a second desktop or CLI host can distinguish live work from an interrupted process.

`Tasks`, `GetTask`, `WaitAsync` and `CancelAsync` expose the lifecycle. Cancellation records the final state before stopping a provider. Abandon stops only the selected task. RequestCancel includes descendants. Terminate additionally waits for local runners to exit. Another live host observes persisted cancellation on its next check.

Terminal results, notices and traces are recorded transactionally. Results over 32 KiB become an owned `result.json` artifact. `ReadArtifact` requires the caller's agent and session. The journal keeps running tasks and up to 2,000 recent records. `PurgeExpired` removes terminal records older than seven days by default and cascades to their artifacts. Startup reconciles abandoned workers against durable run outcomes and marks unrecoverable work failed. Recovery never replays tools.

Run `dotnet test tests/QwenPaw.Inbox.Tests -c Release` from the dotnet directory. Multi-host runtime checks also run in `QwenPaw.Api.Tests`.
