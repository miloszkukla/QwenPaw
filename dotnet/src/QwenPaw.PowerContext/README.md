# PowerContext memory for the native host

This optional backend talks to a separately operated PowerContext server. It follows
the [upstream plugin](../../../plugins/memory/powercontext/README.md) HTTP contract.
The host must explicitly select it for each agent. Creating the service performs
local identity setup. Network access starts only on an enabled automatic operation
or an approved tool call.

## Host contract

1. Validate a `PowerContextOptions` value before saving settings. Store the name
   of a secret variable separately and resolve its value at connection time.
   Keep bearer tokens out of settings, logs, prompts, tool arguments and exports.
   If a configured secret is unavailable, leave the backend disconnected.
2. Create one `PowerContextService(profileRoot, agentId, options, token)` per active
   configuration. Use the canonical profile root even for a custom workspace.
   Construct it off the UI thread since first use may write the installation ID.
3. Use `service.Attach(workspace)` for eligible local interactive chat turns only.
   It preserves other file tools and reviews, replaces local memory search and
   requests the workspace documents with an empty local search query. The runtime
   must preserve `RequiresApproval` on both remote tools and approve the exact
   call before executing it. Registering `service.Tools` separately is unnecessary
   when using the wrapper.
4. After a successful eligible user turn, await `PersistAsync(messages, token)`
   once with a recent chronological window from that chat. Avoid background jobs,
   restored profiles, synthetic turns, aborted turns and retries. The remote
   remember API has no idempotency key. A timeout can leave the write outcome
   unknown.
5. On disconnect, reconfiguration, agent removal or shutdown, dispose the service
   and release its workspace wrappers. Disposal cancels outstanding requests.

The host can call `RecallAsync(query, token)` directly when assembling context
itself. Use only one recall path per turn. Both automatic switches default to
`false`. A disabled or empty operation returns an empty string or `false`.
Remote failures also return those values and set `LastError` to a bounded
diagnostic without response content. A subsequent successful automatic request
clears the diagnostic. Explicit tools return a tool error on failure. Caller
cancellation propagates through every path.

## Configuration and data boundaries

| Option | Default | Meaning |
|---|---|---|
| `BaseUrl` | Required | HTTPS or loopback HTTP. A path prefix is allowed. Embedded credentials, queries and fragments are rejected. |
| `ScopeId` | Empty | Resolve the installation and agent scope. Enter the same explicit value only to intentionally share memories. |
| `Timeout` | 10 | Seconds for the complete HTTP exchange, from 1 to 60. |
| `AutoRecall` | Off | Send a nonblank user query before an eligible turn. |
| `AutoPersist` | Off | Send recent visible goals and answers as a task state after an eligible turn. |
| `MaxResults` | 3 | Automatic search limit, from 1 to 50. |
| `MaxContextBytes` | 12000 | UTF-8 bytes for the complete recall block, from 1024 to 32768. |

The default scope is `qwenpaw:<installation_id>:agent:<agent_id>`. The ID is
published atomically under `plugin-state/memory-powercontext/installation-id`.
An existing valid legacy `powercontext_installation_id` in the same profile's
`config.json` is adopted on first use. A corrupt published ID or redirected
state path stops initialization. Keep this identity local to the installation.
When moving to another machine, review any intentional shared scope explicitly.

Both tools use POST requests with the bound scope. `memory_search` sends
`query` and `limit` to `v1/memory/search`. It filters by `min_score` locally and
labels the complete result as untrusted history. Each included hit preserves its
family, artifact ID, revision, entry ID, entry version ID and scope. The byte
budget includes labels, citation text, separators and truncation markers.
`memory_remember` sends `kind` and `text` to `v1/memory/remember`. Explicit writes
over 8000 UTF-8 bytes fail before transport. Automatic writes share that budget
between up to three requests and two visible final answers. They omit tool calls,
tool results, hidden Scroll headlines, attachments, reasoning and synthetic,
partial or failed messages. Requests containing the configured bearer value in
the query, kind or text are rejected. Visible user and assistant text can still
contain sensitive data. Enable automatic transfers only for a suitable server
and scope.

Requests use a dedicated client with redirects, cookies and proxies disabled.
Response bodies are capped at 3 MiB even without a content length. Local argument
validation and response schema checks reject malformed or ambiguous values.

## Offline verification

From the native `dotnet` directory, run
`dotnet test tests/QwenPaw.PowerContext.Tests -c Release`. Tests use synthetic
HTTP handlers, a scripted model, temporary profiles and the native runtime.
They require no live PowerContext deployment, model or credentials.
