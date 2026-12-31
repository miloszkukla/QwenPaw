# QwenPaw ACP

The .NET client and server speak [Agent Client Protocol v1](https://agentclientprotocol.com/protocol/initialization) over newline-delimited UTF-8 JSON-RPC. Use `qwenpaw acp serve` to expose the selected QwenPaw agent. Keep stdout exclusively for protocol messages. Applications can host the server directly.

```csharp
using QwenPaw.Acp;

var agent = host.CurrentAgent;
var server = new AcpServer(host.Runtime, host.Store, agent.Id, host.Workspace(agent.Id).Root);
await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cancellationToken);
```

The host owns the store, runtime and streams. A connection is bound to the selected agent. New sessions persist in the existing store under the ACP channel. Only matching ACP sessions can be listed or loaded. `session/load` replays messages and tool results. `session/resume` continues silently. `session/close` releases the live session and preserves its history. Client working directories are session metadata. The host-selected workspace remains the only workspace used by QwenPaw.

[Prompts](https://agentclientprotocol.com/protocol/prompt-turn) support text, image, audio and embedded resources. Resource links are passed as text. The server never resolves them automatically. Each session permits one prompt at a time. Cancellation and disconnects stop the associated live run, including pending approvals. The server relays text, thought, tool and usage updates. Coalesced runtime updates are reconciled with persisted messages.

The `mode` config option selects `default` or `no_tools`. Default uses configured tools with normal runtime approval policies. The second option exposes no tools. The `model` option selects one of the configured provider and model pairs for this session. The server also understands the original `session/set_model` request. It rejects permission bypass and client-supplied MCP servers. Configure integrations on the host. There is no ACP authentication prompt on the QwenPaw side. Only connect trusted clients to these streams.

## Running another agent

The CLI accepts `qwenpaw acp run <working-directory> <prompt> -- <trusted-executable> [arguments...]`. An interactive CLI can approve a single action. Redirected input declines permission requests. Embedders can use the typed API.

```csharp
var launch = new AcpLaunch(absoluteExecutable, absoluteDirectory, arguments);
await using var client = await AcpClient.StartAsync(launch, cancellationToken);
var session = await client.NewSessionAsync(launch.WorkingDirectory, cancellationToken);
var result = await client.PromptAsync(session.SessionId, prompt, onUpdate: update =>
{
    if (update.Kind == "agent_message_chunk")
        Console.Write(update.Text);
}, cancellationToken: cancellationToken);
```

Choose the executable yourself. An external program runs with your OS account's access. The launcher passes arguments individually and starts without shell expansion. It passes basic paths and locale settings, plus any variable names explicitly selected through `EnvironmentVariables`. The client does not offer filesystem or terminal RPC services. `ConnectAsync` also accepts caller-owned streams.

Use `Capabilities` before invoking optional session and media methods. For [tool approvals](https://agentclientprotocol.com/protocol/tool-calls), provide `onPermission` that presents the title, input and options, then returns the selected opaque option ID or null. Missing handlers, cancelled dialogs and unknown IDs fail closed. Keep update callbacks short. `CancelAsync` asks the agent to stop and lets the prompt return its stop reason. Cancelling the caller's token drains the pending turn and propagates cancellation.

## Delegation from a local chat

The [upstream delegation tool](../../../src/qwenpaw/agents/tools/delegate_external_agent.py) is opt-in. The host owns the runner list and one long-lived `AcpDelegation` pool per enabled agent. Create it from trusted settings outside the workspace. Return `pool.Bind(chat)` from the runtime extension callback only for the selected agent's active local console chats. Omit the binding when disabled.

```csharp
var runner = new AcpRunner("helper",
    new AcpLaunch(absoluteExecutable, absoluteWorkspace, ["--acp"], ["HELPER_SERVICE_KEY"]),
    MaxRuntimeSeconds: 300).Validate();
await using var pool = new AcpDelegation(agentId, [runner]);
ToolBinding binding = pool.Bind(chat);
```

`ToolBinding` lives in `QwenPaw.Runtime`. Keep `Delegates`, `RequiresApproval` and `Review` intact. The runtime checks the binding before execution and requires a separate owner decision for each call. Hosts implementing their own dispatch must enforce the same checks, display the entire `pool.Review(chat, call).Message` as untrusted text and reject any blocked or unapproved call. Calling the execution delegate directly bypasses the host's approval UI.

| Action | Accepted input and behavior |
| --- | --- |
| `list`, `status` | List the configured names, states and deadlines. Supply `runner` to `status` for the latest bounded output and any pending permission. |
| `start` | Open an isolated process and session for this chat and runner. An omitted or blank `message` defaults to `hi`. |
| `message` | Send a nonblank prompt to this chat's existing session. One turn can run at a time. |
| `respond` | Present the owner with the requested action first. Supply the returned `permission.permission_id` as `permission_id` and the selected `option_id` as `message`. |
| `cancel` | Cancel a running or suspended turn. A responsive session stays available for another message. |
| `close` | Stop the session and dispose its process. Repeating this operation is safe. |

Each action other than `list` or aggregate `status` requires the exact configured `runner` name. `start` and `message` allow a shorter `max_runtime` in seconds from 0.1 up to the configured limit. This single deadline includes startup and time spent waiting for user choices. The default limit is 300 seconds, configurable from 1 to 3,600. Cancellation can take additional time while draining the session and shutting down the process.

The model sees the permission title, kind, fresh request ID and single-use options. Only `allow_once` and `reject_once` are eligible. No option is selected automatically. The owner's response approval includes the exact proposed option and the external tool input when supplied. Input over 4,096 JSON characters, unsupported choices and ambiguous requests fail closed. The binding rechecks the chat, pending request and exact option immediately before forwarding. Declining a QwenPaw approval leaves the runner waiting until cancellation, timeout or a separate approved reply. Use a `reject_once` response to send a denial to the runner.

The client retains up to 12,000 characters of assistant text per current turn. Thought chunks, raw tool input and process diagnostics stay out of tool results. Session state is in memory. Up to eight sessions can be active by default, configurable from 1 to 32. The pool periodically closes idle sessions after 30 minutes by default. Call `await pool.CloseChatAsync(chat.Id)` before archiving, replacing or deleting a chat. This also invalidates old bindings. Dispose the pool before changing runner settings or removing an agent, and on host exit.

### Trust boundary

Only the owner can select the executable, arguments, working directory and environment variable names. Avoid secret arguments, shell command strings, automatic approval flags and executables in writable workspaces. The launcher rejects the host's reserved owner, mobile and vault credential names. Use dedicated runner credentials. The delegate suppresses direct echoes of their values, but an external process can transform or disclose data through its own channels.

ACP isolates conversation state. The child still has the operating system account's permissions and can use its own filesystem, network, stored credentials and native tools. Use a separate account or sandbox when required. Configure the external agent to request permissions. A program that performs work without making an ACP permission request cannot be constrained by the response dialog.

## Validation

Run `dotnet test tests/QwenPaw.Acp.Tests -c Release` from the `dotnet` directory. The offline tests use real named pipes, the SQLite store and the native runtime. Two additional POSIX fixtures launch explicit local executables. The client also works with the [upstream Python test agent](../../../tests/unit/cli/tui/_fake_acp_agent.py) when the upstream ACP test dependency is installed. Python is optional for that interoperability check.

Delegation tests use local scripted peers and a POSIX stub. They cover permission replay, owner-only approval details, concurrent responses, cross-chat isolation, credential filtering, timeout, cancellation, idle expiry and process cleanup. They need no installed external agent or network service.
