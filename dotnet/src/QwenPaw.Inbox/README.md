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

## Tool offload

Approved shell, web and MCP calls in a full local chat stay in the foreground by default. Choose **Move to background** while one is running, or turn on automatic offload for the active agent under **Settings**. Automatic mode moves the call halfway through its timeout. **Keep in chat** cancels the automatic move for that call. You can still move it manually. With eight background tools already active for this agent in this host, the next call stays in chat.

The original call keeps its execution timeout, cancellation handle and workspace protection. The agent gets a task ID and can continue independent work. Its `background_tool_result` tool can read that chat's output in pages or wait up to 15 seconds. The owner can view or save output under **Inbox → Tasks**. Notifications omit the output text. Stop the task there to cancel it. A different host sees the durable cancellation and the worker checks every quarter second. Closing the worker host cancels unfinished work. A one-shot CLI chat waits for its remaining tools before exiting.

### Foreground calls

`ToolOffloads.ActiveCalls(agentId, chatId: null, limit: 100)` lists up to 100 eligible calls in this process. Pass the local chat ID to narrow the view. Each snapshot contains a fresh local invocation ID, the run, agent and chat IDs, a bounded tool name, monotonic elapsed time and optional time left before automatic offload. It omits provider call IDs, arguments, URLs, session names and output.

Check `CanKeep`, `CanMove` and `CanCancel` before offering actions. After an explicit owner choice, call `Control(agentId, item.RunId, item.Id, action, item.ChatId)`. Refresh if it returns false. The coordinator checks the identifiers, state, time and capacity again under its lock.

- `Keep` suppresses a pending automatic move. Neither keeping nor moving extends a tool or transport timeout.
- `Move` reserves one of eight background slots for this agent. During the transfer the call shows `Moving` and rejects more foreground actions. Completion before transfer returns the actual result without creating a job. After transfer use the existing task ID and task controls.
- `Cancel` asks the tool to stop and shows `Cancelling` until it exits. Cooperative cancellation returns a paired tool error to the model and leaves the chat running. A tool that ignores cancellation can still return its actual result. Side effects may already have occurred. Stopping the whole chat or shutting down still cancels the enclosing operation.

See the [local owner API](../QwenPaw.ManagementApi/README.md#foreground-tool-calls) for the corresponding loopback routes.

```sh
qwenpaw task offload on
qwenpaw task list
qwenpaw task output TASK_ID
qwenpaw task cancel TASK_ID
qwenpaw task offload off
```

Run `dotnet test tests/QwenPaw.Inbox.Tests -c Release` from the dotnet directory. Multi-host runtime checks also run in `QwenPaw.Api.Tests`.
