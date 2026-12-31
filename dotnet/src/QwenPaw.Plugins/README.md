# QwenPaw.Plugins

The .NET host discovers local QwenPaw packages and runs explicitly trusted tool workers. It reads the upstream plugin.json shape, including localized metadata, SDK capabilities, disabled directories, PawPort preparation markers and uninstall records.

Upstream Python SDK plugins register ordinary tools inside Python. Their manifests are visible for inspection. Running a tool on the native host requires an executable adapter and a static tool declaration. The native profile uses the launch line, Content-Length framing, generation identity and control flow from [QwenPaw plugin execution](../../../src/qwenpaw/plugins/execution). It adds a declared mapping from tool names to worker RPC methods. It does not import Python modules, install dependencies, load JavaScript or run arbitrary registration code.

## Host API

1. Construct `PluginCatalog(pluginsDirectory, stateDirectory, readSecret)`. Use a host-owned local source directory and a separate, private state directory outside it. Both paths must be absolute. The optional secret reader receives only the agent ID, plugin ID, declared setting name and cancellation token. Look up secrets using all three names. Give the worker access only to values explicitly approved for that plugin.
2. Call `Discover(agentId)` for the plugin list and per-source issues. `Inspect(agentId, pluginId)` returns one unambiguous entry. Display its source path, revision, capabilities, tool schemas, executable and requested secrets. Let the user review the source files. Treat all descriptions and instructions as untrusted text.
3. On explicit trust, call `Trust(agentId, pluginId, reviewedRevision)`. Save the revision from what the user actually reviewed. Re-reading a fresh revision immediately before granting trust would defeat this check. A new trust decision leaves the plugin and every tool disabled.
4. Use `Configure(agentId, pluginId, configJson)` to replace ordinary JSON settings. Use `GetConfiguration` to edit them. This storage is local plaintext. Do not enter credentials there. The SDK config capability is required. Reserved framework keys, declared secrets and common credential keys are rejected.
5. Call `SetEnabled(agentId, pluginId, true)` and `SetToolEnabled(agentId, pluginId, toolName, true)` for each selected tool. `RevokeTrust(agentId, pluginId)` removes that agent's settings and cancels its active calls, including when a package is missing. Changing settings invalidates existing bindings.
6. Append `await catalog.BindToolsAsync(chat, cancellationToken)` to the host's runtime extensions. Every resulting `ToolDefinition` has `RequiresApproval` set. PawRuntime must approve the exact tool and arguments on every call. Its post-approval executor is a privileged API. Never expose a binding's Execute delegate directly to a model or web client.

Discovery, review and enablement start no processes. After approval, the host rechecks grants and arguments, resolves scoped secrets, copies the package to a private temporary directory and compares its digest with the reviewed revision. An edited or moved source requires a fresh trust decision. The worker receives a minimal environment, the selected settings and the approved call. Diagnostic output is drained without forwarding it. Text containing an exact secret value is withheld. A process running with the user's permissions can still access local files and network services. Only trust code you are willing to run under that account.

## Native plugin example

Create a .NET 11 console project that references QwenPaw.Plugins. Its Program.cs can use the provided worker entry point.

```csharp
using QwenPaw.Plugins;

return await PluginWorker.RunAsync((call, cancellationToken) =>
{
    cancellationToken.ThrowIfCancellationRequested();
    var message = call.Arguments.GetProperty("message").GetString();
    var prefix = call.Config.TryGetProperty("prefix", out var value) ? value.GetString() : "";
    return Task.FromResult(new PluginResult(prefix + message));
});
```

Publish the project and place the complete output in one direct child of the host's plugins directory. Include its runtime configuration, dependency metadata and local assemblies. Add this plugin.json beside the output, adjusting the DLL file name to match the project.

```json
{
  "id": "echo-demo",
  "name": "Echo demo",
  "version": "1.0.0",
  "type": "tool",
  "entry": { "backend": "EchoDemo.dll" },
  "sdk": { "version": "1.4.0", "capabilities": ["tools", "config"] },
  "meta": {
    "execution": "qwenpaw-tools-v1",
    "tools": [{
      "name": "echo",
      "description": "Return one short message.",
      "method": "sample.echo",
      "timeout": 10,
      "input_schema": {
        "type": "object",
        "properties": { "message": { "type": "string", "minLength": 1, "maxLength": 256 } },
        "required": ["message"],
        "additionalProperties": false
      }
    }]
  }
}
```

The host supports SDK versions 1.0 through 1.4.0 and tool workers declaring tools, config and logging. Use `sdk.secrets` for explicitly scoped secret names. The method defaults to `tool.<name>`. Execution and RPC control methods are reserved. Tool inputs use a local JSON Schema subset with objects, required fields, boolean additionalProperties, arrays and items, scalar types, enum, minimum, maximum, string lengths and array size limits. Unknown assertions and external references are rejected.

## Protocol and limits

Each approved call gets a new process and generation. The host writes one UTF-8 launch JSON line. Subsequent JSON-RPC 2.0 messages use one Content-Length header and a CRLF blank line. The worker sends execution.dependencies and execution.hello requests, receives acceptance for both, then sends execution.ready. Its dependency snapshot describes the native runtime with no Python packages. The compatibility field python_abi carries the runtime label. The host checks the generation, instance, source revision and platform tag.

The host then requests the declared method with name, arguments, workspace_id, session_id and tool_call_id. A response carries a string or SDK-style text content blocks and is_error. The host sends execution.stop and waits for acknowledgment. Cancellation requests use request.cancel. No reverse host services are exposed. A missing reply or timeout can leave the outcome unknown. The host never retries a tool automatically.

A package is limited to 1,024 entries and 64 MiB with a 256 KiB manifest. The host checks every copied file, including sidecars. Symbolic links and reparse points are rejected. Linux also rejects hard links and nonregular files. Each header is limited to 8 KiB and each frame to 1 MiB. Startup has 10 seconds, tool calls have 1–120 seconds and graceful stop has 2 seconds. Up to four calls may run per agent and plugin. Tool result text is limited to 50,000 characters.

## Verification

Run `dotnet test dotnet/tests/QwenPaw.Plugins.Tests -c Release` from the repository root. Tests build a [local worker fixture](../../tests/QwenPaw.Plugins.Tests/Worker/Program.cs), launch it over redirected pipes, and cover approval metadata, trust changes, agent isolation, malformed packets, cancellation and cleanup. No external plugin service is required.
