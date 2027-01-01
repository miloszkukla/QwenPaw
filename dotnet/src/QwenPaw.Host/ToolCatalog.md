# Built-in tool settings

Open **Workspace → Tools** to review the selected agent’s preferences. Search by native ID, description or group. A checkbox saves one preference immediately. **Enable all** and **Disable all** include filtered-out rows. The desktop supplies seven languages and keeps the model-facing IDs unchanged.

## Host API

```csharp
var snapshot = host.ToolCatalog(host.CurrentAgent.Id);
var read = snapshot.Tools.Single(t => t.Id == "read_file");
var changed = host.ChangeTools(snapshot, enabled: false, toolId: read.Id);
var restored = host.ChangeTools(changed, enabled: true, toolId: read.Id);
var disabled = host.ChangeTools(restored, enabled: false);
```

A snapshot belongs to its creating host and selected agent. Use the returned snapshot for subsequent edits. Individual IDs match exactly, including case. A null tool ID selects all built-ins. An empty string, wildcard or unrecognized ID is rejected. Bulk updates preserve unknown disabled IDs, including extension and future-version preferences.

`PawStore.UpdateDisabledTools(AgentProfile expected, string[] disabledTools)` compares the original list with the current one and writes only the new disabled list in a transaction. Concurrent profile edits survive. A change to the list or a deleted agent rejects the edit. The desktop refreshes a conflicting view and asks the user to review current preferences.

## Reading the catalog

- `Enabled` means the individual preference allows the tool. `ToolsEnabled` is the separate master switch. `Availability` describes other known restrictions, including workspace security, shell access, Scroll, history queries, loop settings and integrations. The catalog never changes those settings.
- `Ready` means no additional gate is known for a normal interactive local chat. `Conditional` means chat context, model capability, a session grant or another runtime check matters. A CLI process cannot see grants held only in a different desktop process.
- `RequiresApproval` describes the native tool definition. Additional checks can apply per action. Chrome confirms requests in the extension and batches preserve individual tool checks. Shell commands without required isolation can reach outside the workspace.
- The 82 stable IDs describe native workspace, runtime and integration tools. Enumeration uses static descriptions, profile settings and local grant state. It never binds tools, initializes a workspace, resolves credentials, starts a helper or contacts a provider. Dynamic MCP or plugin names and Python-only tools are excluded.
- Changes affect future tool selection. The runtime owns checks during active turns. Editing a preference does not stop or undo work that has already started. Automatic context and other independently configured features keep their own settings.

## CLI integration

In `Program.DispatchAsync` route the command to the private `ToolCatalog(string[] args)` method.

```csharp
            case ["tools", .. var tools]:
                ToolCatalog(tools);
                return;
```

The help entry is

```
        tools [list [query]] | enable <id> | disable <id> | enable-all | disable-all
```

Examples for a selected agent follow. The command returns JSON with the agent ID, master switch and matching rows. Searching is case-insensitive. Mutation commands return the refreshed catalog.

```sh
qwenpaw --agent editor tools list "Files"
qwenpaw --agent editor tools disable execute_shell_command
qwenpaw --agent editor tools enable read_file
qwenpaw --agent editor tools disable-all
qwenpaw --agent editor tools enable-all
```

`agents tools on|off` controls the master switch. `chat --list-tools` shows the smaller set eligible for explicit next-message selection.
