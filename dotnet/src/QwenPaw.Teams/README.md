# Local agent collaboration

Create one service per host after the runtime and inbox have opened. It uses the host's conversation store and existing background tasks. It opens no listener and owns no resources.

```csharp
var teams = new TeamService(store, runtime, tasks, workspace);
var available = teams.Agents(callerChatId);
var answer = await teams.ChatAsync(callerChatId, new AgentRequest(targetAgentId, "Review the plan"), token);
var followUp = teams.Submit(callerChatId, new AgentRequest(targetAgentId, "Check the revision",
    SessionId: answer.Task.TargetSessionId, ClientRequestId: "review-revision-1", NotifyUser: true));
var progress = teams.Progress(callerChatId, followUp.TaskId);
var wait = await teams.WaitAsync(callerChatId, [followUp.TaskId], cancellationToken: token);
if (!wait.TimedOut)
{
    TeamReply reply = teams.Retrieve(callerChatId, followUp.TaskId);
}
```

The optional workspace callback takes an agent ID and returns its `WorkspaceService`. It is needed only for a named skill selection. Check `reply.Task.State` before using `reply.Text`. `Get`, `List`, `Progress`, `Retrieve`, `WaitAsync` and `CancelAsync` take the original caller chat ID. Continue an inter-agent dialogue with its target **session** ID. Each request gets its own **task** ID. A session without an explicit ID always starts fresh.

## Host configuration

Keep the seven additional tools **opt-in per agent**. The built-in runtime already offers agent discovery and basic delegation. Additional schemas consume useful context on a small local model. Register these bindings only in the host's interactive tool extension callback when enabled.

```csharp
if (store.Setting("team-tools:" + chat.AgentId) == "1")
    tools.AddRange(teams.Bind(chat));
```

The host remains responsible for authorization before calling the service directly. A tool binding must be dispatched by `PawRuntime` so its approval flag is enforced. The user approves the exact arguments for `chat_with_agent`, `submit_to_agent`, `spawn_subagent` and `cancel_agent_task`. Read-only `check_agent_task`, `list_agent_tasks` and `wait_agent_tasks` stay scoped to the calling conversation. `check_agent_task` returns a next offset for lengthy text. Supply that offset to read the next page. The host can retrieve the full owned result in one call.

## Workers and limits

- `RunSubagentAsync` waits for one worker. `Spawn` returns a handle. `SpawnBatchAsync` validates 1–10 specs before launching and reports results in input order. Up to three dispatch operations can run concurrently. A per-caller mutex serializes the final capacity check and allocation across local hosts. The active limit is ten team tasks per caller chat, including foreground work. A capacity or runtime failure during a batch is reported per item.
- Agent consultations use the target agent's profile, settings and workspace. Workers use the caller's agent and model in a new chat. Delegated runs are noninteractive and cannot approve tool calls, load host extension tools, or recursively delegate. A tool requiring approval is denied by the runtime. An empty `AllowedTools` array disables all tools.
- `Fork: true` copies visible settled user and assistant text from the last 200 source rows. It omits partial responses, tool exchanges, attachments, private reasoning and Scroll headlines. It does not create a Git worktree. A fresh worker receives no dialogue history.
- By default workers share normal workspace context. A non-null `Skills` array suppresses automatic memory and skill context and limits tools to time and token usage. Only selected, enabled skill documents are included as untrusted text in the worker prompt and stored in that worker's history. Use `Skills: [], AllowedTools: []` for a worker with no workspace references or tools.
- Foreground consultations default to 300 seconds, foreground workers to 600 and background tasks to 3,600. Explicit timeouts must be positive and at most 24 hours. An individual `WaitAsync` accepts 0–60 seconds. A wait timeout leaves the work running. Cancelling a foreground call stops its task.

## Persistence

Task ownership includes agent, session, user, channel and the originating chat's immutable identity. A worker cannot access the caller's task list. Repeating an identical client request ID and payload returns the existing task while retained. A conflicting payload is rejected. Reopening the profile keeps completed responses, including large result artifacts. Progress uses a matching live snapshot or saved rows for that run and omits hidden assistant headlines.

Keep the owning host alive to run background work. Clean shutdown cancels outstanding tasks. A second CLI or desktop host can inspect and cancel a live worker. After an abrupt process loss, inbox reconciliation recovers the durable outcome when available and otherwise marks the task failed without replaying tools. Task retention follows the inbox journal.

Run `dotnet test tests/QwenPaw.Teams.Tests -c Release` from `dotnet/`. The tests use isolated temporary profiles and a scripted offline provider.
