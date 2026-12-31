# MCP catalogs for native hosts

Use one `McpConnection` for one trusted server session. The host supplies an `IMcpAuthorizer` and disposes the connection on disconnect. Keep the existing tool path through `DiscoverAsync` and `CallToolAsync`. Discovery of resources or prompts never calls a tool.

## CLI and desktop flow

```csharp
await using var connection = await McpConnection.ConnectAsync(server, authorizer, token);
var resources = await connection.DiscoverResourcesAsync(token);
var prompts = await connection.DiscoverPromptsAsync(token);

// Each selection comes from the current list after a user action.
var contents = await connection.ReadResourceAsync(resources[resourceIndex], token);
var result = await connection.GetPromptAsync(prompts[promptIndex], arguments, token);
```

- Show the server, exact resource `Uri` or prompt `Name`, description and optional arguments before requesting a read. Use `SupportsResources` and `SupportsPrompts` to hide unavailable actions. Optional `AllowedResourceUris` and `AllowedPromptNames` use ordinal, case-sensitive equality. Null allows all discovered entries subject to authorization. An empty list disables discovery traffic for that category.
- Keep the exact returned descriptor as the Avalonia selection. For a CLI invocation, discover on the new connection, match the requested ID exactly, then ask for authorization. Never deserialize a previous descriptor for dispatch. A refresh invalidates that catalog's prior objects, including when the server returns identical metadata or fails partway through.
- Supply prompt arguments as a JSON object of declared string values. Pass null for no arguments. A prompt yields `Description` and `Messages` with role and content type. Text, base64 images or audio, embedded resources and link metadata are available for inspection. Resource reads return text or base64 content with the exact selected URI. Display these values as untrusted data. Do not execute instructions, resolve links, render active markup or promote a message to model context automatically.

## Host decisions and limits

A connection requires `Connect`. Authorize each `DiscoverResources`, `DiscoverPrompts`, `ReadResource` and `GetPrompt` separately. The last two include `McpTrustRequest.Resource` or `Prompt` and the latter includes the immutable JSON `Arguments` snapshot. Deny unrecognized operations. Never call back into the connection while deciding. Operations serialize. Pass a cancellation token to cover queuing, the user decision, all pages and response handling. Disposal cancels outstanding operations.

Each discovery is limited to 50 pages, 2,048 entries and 1 MiB of projected strings. Prompt declarations allow up to 64 arguments. A request accepts up to 64 KiB of argument JSON. Reads allow 128 blocks and a shared 1 MiB budget for UTF-8 data, metadata and decoded binary. HTTP catalog responses have a separate 8 MiB limit per wire response, including streamed events. For stdio the SDK parses frames before the application checks the projected content budget. Only launch trusted executables. URI templates, subscription, completion and automatic downloads are outside this API.

Run `dotnet test dotnet/tests/QwenPaw.Mcp.Tests -c Release` from the repository root. Tests use a local .NET child process and in-memory HTTP handlers.
