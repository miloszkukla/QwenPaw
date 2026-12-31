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

## Validation

Run `dotnet test tests/QwenPaw.Acp.Tests -c Release` from the `dotnet` directory. The offline tests use real named pipes, the SQLite store and the native runtime. Two additional POSIX fixtures launch explicit local executables. The client also works with the [upstream Python test agent](../../../tests/unit/cli/tui/_fake_acp_agent.py) when the upstream ACP test dependency is installed. Python is optional for that interoperability check.
