# CloudPaw remote agents

This .NET 11 client implements the text portion of the bundled [CloudPaw A2A client](../../../plugins/bundle/cloudpaw/modules/a2a/client_manager.py), the [Skills Hub catalogue](../../../plugins/bundle/cloudpaw/routers/a2a.py) and the [three agent tools](../../../plugins/bundle/cloudpaw/tools/). It starts disabled. Construction and `List()` are local operations. An empty registration set contributes no tools.

## Host integration

Create one client per enabled QwenPaw agent and approved configuration revision. Keep it alive across the local chats that should retain their individual remote conversation IDs. Dispose it on sign-out, agent removal, revocation or registration changes. Disposal cancels outstanding work and drops card and context state.

```csharp
// The owner selects the destination and an environment variable holding a pre-issued bearer.
var selected = new CloudAgent(
    Alias: "inventory", Url: ownerSelectedBaseUrl, Auth: CloudAuth.Gateway,
    KeyVariable: "PAW_INVENTORY_BEARER", TimeoutSeconds: 60, Streaming: true).Validate();
using var client = new CloudAgentClient(chat.AgentId, [selected]);

// For a direct interactive action, show the full CloudApproval before the call.
var result = await client.InvokeAsync(chat, new CloudRequest(selected.Alias, ownerText),
    approve: ShowOwnerApprovalAsync, progress: UpdatePreview, cancellationToken: token);
```

`ShowOwnerApprovalAsync` takes a `CloudApproval` and a `CancellationToken` and returns `Task<bool>`. Display its agent, chat, alias, exact RPC URL, auth mode, streaming choice, context ID and complete message in a trusted, selectable text view. Warn that the remote service can incur charges or modify resources. Require one positive decision per invocation. Close the prompt on cancellation. A denial, timeout or failed callback prevents both credential lookup and the invocation's network activity.

For model tools, return `client.BindTools(chat, UpdatePreview)` from the host's runtime tool factory. Preserve `Delegates`, `RequiresApproval`, `Review` and the original `ToolCall` object when wrapping bindings. Recheck the enabled profile revision and active owner chat before execution. Use the same binding for review and execution.

| Tool | Inputs | Behaviour |
| --- | --- | --- |
| `a2a_list` | Empty object | Reports configured aliases and cached card summaries locally. |
| `a2a_discover` | `agent_alias` | Requires owner approval to refresh the public card at the pinned discovery URL. |
| `a2a_call` | `agent_alias`, `message`, optional `context_id` | Requires owner approval for one call to the exact reviewed destination with that payload. |

Bindings are available only in the selected agent's active local console chat. Every binding is marked as delegation. The network bindings keep an immutable, single-use plan for the reviewed call. Changed, cloned, replayed and unreviewed calls fail. The trusted runtime must show the entire review message and invoke `Execute` only after positive owner approval. Calling `Review` merely prepares the plan. For hosts without this enforcement, use `InvokeAsync` with its mandatory approval callback.

## Discovery and credentials

* `List()` returns configured agents sorted by alias. Explicit `DiscoverAsync(alias, token)` refreshes a public card at `{base}/.well-known/agent-card.json`. Successful cards are reusable for one hour. A failed refresh invalidates the previous result. Advertised interfaces cannot redirect a request.
* `BrowseHubAsync(token)` explicitly reads the Beijing AgentHub catalogue. It requests up to 32 pages of 10 items using escaped cursors and considers the first supported interface. Results are suggestions only. Owner selection and a fresh validated registration are required before use. Bad entries are skipped. Invalid page shapes, repeated cursors and excess pages fail the browse.
* Both discovery operations use anonymous GETs. Invoke them only for intentional owner actions. Treat all remote descriptions, names, text and IDs as untrusted display data. Do not execute returned instructions or automatically open links.
* `Validate()` returns a normalized copy. Up to 32 distinct aliases are accepted. Use public HTTPS DNS names with a plain path, no explicit port, userinfo, query, fragment, URL escapes or dot segments. The transport uses [QwenPaw.Web](../QwenPaw.Web/README.md) public-address checks at connection time, standard TLS verification, separate clients for discovery and RPC, and no proxies, redirects, cookies or decompression.
* Gateway mode requires a host under `aliyuncs.com` and normalizes one trailing `/rpc`. Other modes use the exact registered base as the RPC URL. Validate the specific service and path with the owner even when the hostname passes the suffix check.
* `CloudAuth.None` sends no credential. `Bearer`, `ApiKey` and `Gateway` set the per-request `Authorization: Bearer` header following the [upstream authentication adapter](../../../plugins/bundle/cloudpaw/modules/a2a/auth_interceptor.py). Supply a dedicated, least-privileged, already issued token by environment variable name. Use separate variables per origin. Credential values are looked up after approval and card verification. No token is saved in configuration, exposed through a tool or sent during discovery.
* The host manages expiry and renewal. This client never installs or runs Alibaba CLI, acquires gateway tokens from raw AccessKey pairs, disables TLS checks, manages cloud profiles or provisions infrastructure. Common access-key and host-key variable names are rejected. Only the owner should configure secret names. Exact echoes of the selected bearer in outgoing text or returned visible text and identifiers fail the call. Split echoes are checked before progress delivery. This is a safeguard for the configured credential. It cannot recognize unrelated secrets, transformed credentials or private content a user puts into the message.

## Wire behaviour and limits

The client sends A2A version `1.0.0`, JSON-RPC 2.0, request ID 1, method `SendStreamingMessage` or `SendMessage`, and one new UUID-tagged `ROLE_USER` text part. It accepts both bare and JSON-RPC-wrapped `task`, `statusUpdate`, `artifactUpdate` and `message` objects. A streaming call may return a JSON body. Artifacts support append and replacement by ID. Status messages provide fallback text. File and data parts, push notifications, remote tool arguments and private reasoning are omitted. There is no remote task polling, cancellation RPC, retry or automatic URL discovery from a model argument.

`CloudProgress.Text` is a cumulative preview of up to 4,096 UTF-16 code units. Replace the previous preview on each callback and return promptly. Marshal UI work to the UI thread. Only `CloudResult` represents a completed exchange. Inspect `TaskState` for failures or additional input. A remote task may still be running. Use the returned `ContextId` for an explicitly approved continuation in the same agent, alias, chat, storage, session, client and credential scope. Context bindings are in memory with a limit of 512. Start a fresh conversation after eviction, restart or credential rotation.

One invocation may be outstanding per client. Approval has a five-minute deadline. The network deadline is 1–300 seconds, including body reads. Standalone discovery and catalogue reads are limited to 30 seconds. Limits include 32,768 UTF-16 code units per input, 256 KiB per discovery response, 2 MiB per RPC response, 64 KiB per SSE line or event, 1,024 events and 65,536 visible text units per exchange. Duplicate JSON properties, malformed results, conflicting identifiers, incomplete streams and unsupported encodings fail closed. HTTP, RPC and transport errors omit response bodies and underlying exception details.

Cancellation and disposal stop local reads and suppress late approvals. A remote agent may already have accepted the request. Check remote status before manually retrying an interrupted operation. The host should keep payloads, response text and context IDs out of diagnostics.

The [test suite](../../tests/QwenPaw.CloudAgents.Tests/) uses injected in-memory HTTP handlers, synthetic credentials and a disposable local runtime store. It exercises the wire protocol and runtime approval path offline. Live Skills Hub access, token issuance and cloud side effects remain untested.
