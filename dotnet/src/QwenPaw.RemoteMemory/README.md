# ADBPG and OpenViking memory

The native host can select either the [ADBPG REST memory service](../../../plugins/memory/adbpg/README.md)
or [OpenViking](../../../plugins/memory/openviking/README.md) per agent. The owner
provides a suitable deployment and a dedicated API key. Both backends start with
automatic transfers disabled. Creating the service initializes local state and
makes no requests.

## Capabilities and settings

| Setting or operation | ADBPG | OpenViking |
|---|---|---|
| `Backend` | `RemoteMemoryBackend.Adbpg` | `RemoteMemoryBackend.OpenViking` |
| `BaseUrl` | REST endpoint including any path prefix | Server endpoint including any path prefix |
| Authentication | `Authorization` with the `Token` scheme | Tenant user key in `X-API-Key` |
| `MemoryIsolation` | Defaults to agent and installation filters | Defaults to one agent per authenticated namespace in this profile |
| `AutoRecall` | Off by default. Search the remote index and eligible local Markdown notes. | Off by default. Request a digest scoped to the mapped session. |
| `AutoPersist` | Off by default. Submit each visible user request separately. | Off by default. Append user requests and visible answers to the session. |
| `Timeout` | 1–300 seconds per request, default 10 | Same |
| `MaxResults` | 1–20 automatic results, default 3 | Same |
| `MaxContextBytes` | 1024–32768 UTF-8 bytes, default 12000 | Same, with additional token and tool limits |
| `RetrievalTokenBudget` | Unused | 64–32000 estimated tokens, default 2048 |
| `CommitPolicy` | Leave at `Auto` | `Auto` or `EveryTurn` |
| Approved tool | `memory_search(query, max_results, min_score)` | `memory_search(query, max_results)` |
| Explicit probe | Search for a fixed connection-check phrase | Resolve the tenant identity via `GET /health` |

Both tools default to five results. ADBPG uses a default minimum score of 0.1.
The host must preserve the tool's approval requirement, check the exact call
and apply agent restrictions. The model cannot select an endpoint, key, scope,
target URI, tenant or session. There is no model-facing write tool.

## Host contract

1. Construct and validate `RemoteMemoryOptions` before saving. Keep only a
   credential variable name alongside the options. Resolve the key privately
   at use time and keep it out of settings, exports, prompts and diagnostics.
2. For an eligible interactive turn create
   `RemoteMemoryService(profileRoot, agentId, chatId, options, apiKey)`.
   Use the canonical profile root and the stable local chat ID. Use a separate
   synthetic chat ID for an explicit probe or configuration check.
3. Use `service.Attach(workspace)` with the agent's local `WorkspaceService`.
   It preserves other workspace tools, replaces the local search definition
   and performs configured recall during context assembly. The standalone
   `service.Tools` and `RecallAsync(query, token)` APIs are available for
   custom hosts and perform remote searches only. Use one integration path
   per turn. Keep restored profiles, scheduled work and background tasks
   disconnected unless explicitly authorized.
4. After a successful turn, confirm the agent configuration is unchanged.
   Await `PersistAsync(messages, token)` with chronological messages belonging
   to this chat and run. It returns true when new work was accepted or a
   pending commit succeeded. A disabled operation, an empty or already
   acknowledged turn, or an unsuccessful operation returns false.
5. Read `LastError` after automatic operations. A recall failure returns an
   empty string or eligible local ADBPG results with a diagnostic. The next
   successful operation clears the error. `ProbeAsync(token)` returns a scoped
   identifier or throws a sanitized `InvalidOperationException`. A successful
   probe cannot confirm server-side memory extraction.
6. Dispose the service when the turn ends or the configuration changes.
   Disposal stops requests and retry delays. Cancellation supplied by the
   caller propagates through the host APIs.

## Scope and trust

Both transports accept HTTPS and loopback HTTP. They disable redirects,
cookies and proxies. JSON response bodies are limited to 1 MiB. Search results
carry an untrusted-history notice within the local UTF-8 budget. Automatic
writes project at most 64 messages and 64 KiB of text. They omit synthetic
messages, tool calls and results, hidden Scroll headlines, attachments,
reasoning, incomplete output and errors. The sender rejects its own API key
in queries and message content. Other sensitive information may still appear
in visible text. Use a service and account authorized to receive it.

ADBPG sends the same agent and installation-scoped user filters when writing
and searching. A scoped run ID is used only on writes. Explicitly disabling
isolation uses the upstream `shared` identity for both filters, which can
expose memories across installations using that service. The attached
workspace adds matching passages from `MEMORY.md` and nested `memory/*.md`
files up to the result limit. Automatic local fallback respects the
workspace's `AutomaticMemory` setting. Local matches stay on the client.

OpenViking derives a session identifier from the resolved account and user,
installation ID, agent ID and chat ID using the upstream hash format. Session
IDs separate conversations. The server's explicit search spans the authenticated
user's long-term memories. Use distinct OpenViking users for isolated agents
and installations. A local marker binds each server and authenticated user to
one agent by default. Only its owner can opt an existing private binding into
sharing. Each additional agent must also opt in. Once shared, use a fresh
tenant user for a private namespace. The marker cannot enforce authorization
on the server, across profiles or through alternate server addresses.

OpenViking context search estimates four UTF-8 bytes per token, reserves room
for the notice and workspace separator, and skips requests with fewer than
64 tokens remaining. Explicit results are limited to 2048 bytes per item and
8192 bytes overall. The automatic commit preset uses a 20-message threshold,
300 seconds idle time, four recent messages and a 60-second minimum interval.
`EveryTurn` sends a null automatic policy and commits after appending.

## Delivery and recovery

Each backend owns a private directory under `plugin-state`. Keep installation
IDs, namespace ownership markers, locks and receipts local to that profile.
Receipts store hashed source IDs, up to 10000 completed messages per scoped
session and at most one pending batch. Concurrent hosts serialize updates.
ADBPG records each accepted request. OpenViking records acknowledged appends
before committing so that a failed commit can resume after a restart. A
subsequent eligible save on that session resumes pending work. There is no
independent replay daemon.

OpenViking retries transient persistence failures twice after delays of one
and two seconds. It keeps stable source message IDs. If a response is lost
after a server accepts a write, a retry can duplicate it unless the server
deduplicates those IDs. A crash before local receipt publication or replay
outside the bounded receipt window has the same limitation. Server-side
extraction can continue after a successful response.

Run `dotnet test tests/QwenPaw.RemoteMemory.Tests -c Release` from the native
`dotnet` directory. The suite uses disposable profiles, a scripted model,
the native approval flow and synthetic HTTP handlers. No accounts are needed.
