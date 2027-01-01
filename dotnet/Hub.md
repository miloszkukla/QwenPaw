# Native Hub for trusted teams

`QwenPaw.Hub` hosts a local team control plane and forwards authenticated HTTP requests to each member's independent [native API](src/QwenPaw.Api/README.md). It targets .NET 11. Use a single Hub process and a dedicated private directory on a local disk. The default listener is `http://127.0.0.1:8000`. Port 0 asks Kestrel for a free port. There is no public listener setting.

**Trust boundary.** People sharing a host must trust one another and the operator. This library separates profile files, bearer tokens and routing. A host running several APIs in one process still shares the OS identity, environment, filesystem access and process privileges. It does not reproduce upstream Bubblewrap, macOS sandbox, Windows process isolation or Docker. Keep shell, plugins and arbitrary subprocess access disabled unless the launcher enforces isolation. Never publish this listener or any profile API.

## Run the trusted local CLI

Build the CLI from the repository root. Choose a new, dedicated directory under a private parent. The initialization command prompts for a password and confirmation without echoing either value.

```sh
dotnet build dotnet/src/QwenPaw.Cli -c Release
dotnet dotnet/src/QwenPaw.Cli/bin/Release/net11.0/qwenpaw.dll hub init-admin owner --root ./team-hub
dotnet dotnet/src/QwenPaw.Cli/bin/Release/net11.0/qwenpaw.dll hub serve --root ./team-hub --trusted-local
```

- Initialization runs once and exits. For automated onboarding, `--password-stdin` requires redirected input containing the password and confirmation on separate lines. Keep them out of arguments, environment variables, logs and shell history.
- Serving requires an initialized directory and explicit `--trusted-local`. Choose `--port 0` for a free loopback port or a number up to 65535. Use `--capacity 1` through `--capacity 128` to change the default of 20 active runtimes. The CLI prints the Hub address. Stop with Ctrl+C or SIGTERM on Unix.
- Start with `hub` as the first command. Normal profile and agent options are unsupported. The dispatch path calls `QwenPaw.Cli.Hub.RunAsync(string[] args, CancellationToken cancellationToken = default)` before opening the operator's usual profile.
- By default the built-in launcher creates one native API and SQLite store per member on demand. Members can manage their own workspaces, chats and files. Chat streams a fixed status message explaining that model inference and external tools are disabled. The `hub-status` entry in the model list is a local placeholder. It performs no inference, has no credential variable and produces no billable model requests. Existing external provider or shell configuration causes launch to fail.
- The launcher has no external model, Codex session, shell, plugins, MCP servers or messaging adapters. Enabling tools in a member's agent settings does not give the status loop a tool executor. Separate authenticated API routes still support guarded file management.

## Open the desktop client

In the desktop app, open **Connections → Team Hub → Open Team Hub**. Enter the port printed by the operator's process. Verify that the service is trusted before typing your password. Sign in with an existing account or use an invitation to register. The [member window](src/QwenPaw.HubClient/README.md) holds a separate session in memory. It does not start the service or share the desktop owner's credentials.

Use **Account** to see usage and manage your runtime. Administrators can issue invitations and manage runtimes without switching their chat identity. **Chat** opens the signed-in member's conversations. Closing the window clears the client session. A running Hub and its stored conversations remain available.

## Opt in to a local model

Start an operator-controlled OpenAI-compatible chat completions server on a separate IPv4 loopback port. Replace the sample port and model name with the ones it serves. Confirm that the server enforces the declared maximum input and output token counts before setting finite budgets.

```sh
dotnet dotnet/src/QwenPaw.Cli/bin/Release/net11.0/qwenpaw.dll hub serve \
  --root ./team-hub --trusted-local --port 8000 \
  --local-endpoint http://127.0.0.1:8081/v1 --model local-model \
  --context-tokens 8192 --max-tokens 512
```

Omit both `--local-endpoint` and `--model` for offline status. Supply them together for inference. The Hub fixes the model and destination for every member from the command line. Each member still has an independent runtime and conversation history. The model service receives the selected text history of each submitted chat, including earlier turns on that profile. Use a trusted stateless service with appropriate log retention. The Hub cannot control what that process stores or forwards.

- The only accepted destination is a literal `http://127.0.0.1:<port>` with no credentials, query or fragment. The optional path may be `/v1` or `/v1/chat/completions`. The client sends one POST to `/v1/chat/completions`. There is no model discovery, redirection, proxy, cookie, environment key, fallback or application retry.
- The provider must accept text messages, `stream: true`, `stream_options.include_usage`, `n: 1` and `max_tokens`. Both standard SSE and a complete JSON response are supported. SSE needs a terminal finish reason and `[DONE]`. Responses are limited to 16 MiB and 1,048,576 UTF-16 code units of text. Connect, initial headers, idle reads and the total call have respective deadlines of five seconds, five minutes, two minutes and ten minutes.
- The CLI disallows workspace, skill, tool, compaction, provider mutation and agent mutation routes in inference mode. Agent tools and shell must already be off. If a member previously enabled tools, start offline, turn them off for that member's agents, then restart in inference mode. No file or tool history is sent. Start a fresh text chat if the existing window contains unsupported attachments or tool calls.
- New inference profiles use the `hub-local` provider ID. Switching modes retains the existing Hub-owned provider ID so stored chats remain accessible. Displayed model and limits are refreshed from startup options. New requests use only the operator's current configuration. Switching back to offline mode disables inference without deleting saved data.
- `--context-tokens` accepts 256–1,048,576 and represents a trusted upper bound on **all** billed input tokens, including the server's chat template. `--max-tokens` defaults to 512 and must be 1–65,536 and no larger than the context bound. Account for reasoning tokens within the completion bound. Omitting `--context-tokens` uses an unverified 8,192-token estimate. Finite budgets reject unverified turns before dispatch.
- Each turn reserves the sum of those two bounds. A completed response with one valid usage total settles to the reported input and output counts. Missing usage, rejection after dispatch, interruption or invalid completion conservatively charges at least the reservation. An overrun is recorded and fails the turn. The server must actually enforce the bounds. The Hub cannot infer a model's tokenization or guarantee a remote process's accounting from payload size.

For a custom host, pass `LocalHubRuntime.WithInference(new Uri("http://127.0.0.1:8081/v1"), "local-model", contextTokens: 8192, maxTokens: 512)` as the launcher in place of `LocalHubRuntime.LaunchAsync`.

## Host integration

Reference `src/QwenPaw.Hub/QwenPaw.Hub.csproj`. Use the same host-owned callback as the CLI for local status mode.

```csharp
using QwenPaw.Hub;

await using var hub = new PawHub(root, LocalHubRuntime.LaunchAsync, capacity: 20);
await using var app = hub.Build(port: 8000);
await app.StartAsync(stop);
try
{
    await Task.Delay(Timeout.InfiniteTimeSpan, stop);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
finally
{
    var drain = hub.Profiles.DisposeAsync().AsTask();
    try { await app.StopAsync(); }
    finally { await drain; }
}
```

Here `root` is an initialized Hub directory and `stop` is the host shutdown token. The optional replacement `HubLauncher` has the signature `Task<HubRuntime> LaunchAsync(HubLaunch launch, CancellationToken cancellationToken)`. It receives a private `ProfileRoot`, stable `UserId` and `ProfileId`, a fresh `ApiToken`, a generation lifetime token `Stopping` and a model wrapper `Wrap`. The launch cancellation token covers startup only. Return a started API at a distinct literal `http://127.0.0.1:<port>/` and an async owner that stops and releases it. Clean up unsuccessful starts. Shutdown may retry a failed owner disposal. See [the local launcher](src/QwenPaw.Hub/LocalHubRuntime.cs) for the complete implementation.

To integrate a different model backend, supply a custom launcher with an independently configured loop per member. Pass `launch.Wrap(inner, policy)` to the member's `PawRuntime` and enforce the budget contract below. For separate worker processes, use an explicit per-user environment, credentials, home directory and `CODEX_HOME` if applicable. Bind each worker to its own profile root. Keep internal tokens out of process arguments, logs and URLs. Cross-process model mediation, credential provisioning and OS sandboxing belong to the host.

## Accounts and requests

Bodies use snake_case JSON. Send a single `Authorization: Bearer <session>` header. The Hub checks the remote address, Host, local port and browser origin. Login and registration together admit up to 30 attempts per minute per Hub process. Control bodies are limited to 16 KiB.

1. Initialize once with `hub.Accounts.InitializeAdmin(username, password)`. The username is trimmed and limited to 64 characters. Passwords must be 8–1,024 characters. Passwords are stored as salted PBKDF2 hashes.
2. POST `/api/auth/login` with `username`, `password` and optional `scope`. The response contains `token`, `user`, `scope` and `expires_at`. A session lasts seven days. Use `control` for account and lifecycle operations, `api` for a personal API client, or `all` for both. The default is `all`.
3. As an administrator, POST `/api/hub/admin/invite-batches` with `{"count":2,"lifetime_hours":24}`. The creation response is the only opportunity to read each code. Issue 1–100 invitations with lifetimes up to 90 days. Give one code privately to each recipient.
4. POST `/api/auth/register` with `username`, `password` and `invite_code`. Redemption and account creation share one transaction. Each code creates one ordinary user. Log in separately.
5. POST `/api/console/chat` with `{"session_id":"demo","prompt":"Describe this workspace."}` and the member's API session. Consume server-sent events immediately and retain `X-QwenPaw-Chat-Id` and `X-QwenPaw-Run-Id`. GET `/api/runs/{id}/events` replays a run. The signed-in account selects the profile even if the request supplies a different conversation `user_id`.

| Route | Access and operation |
| --- | --- |
| GET `/api/hub/healthz`, GET `/api/auth/status` | Local health and initialization status |
| GET `/api/auth/verify`, POST `/api/auth/logout` | Any valid session can inspect its user or revoke itself |
| GET `/api/hub/me`, POST `/api/hub/me/password` | Own account and password replacement with `new_password` |
| GET `/api/hub/me/usage` | Own usage and whether the organization is blocked |
| GET `/api/hub/me/runtime`, POST `/api/hub/me/runtime/{operation}` | Own status, `start`, `stop` or `restart` |
| GET `/api/hub/runtimes`, GET `/api/hub/runtimes/{profile_id}`, POST `/api/hub/runtimes/{profile_id}/{operation}` | Owners see their profile. Administrators can inspect and manage any provisioned profile, including `disable` and `enable` |
| GET or POST `/api/hub/admin/users` | List or create users with `username`, `password` and optional `role` of `user` or `admin` |
| PATCH `/api/hub/admin/users/{id}` | Change `role` or `disabled`. Administrators cannot change their own authorization. Keep one enabled administrator |
| POST `/api/hub/admin/users/{id}/password` or `/revoke` under that user | Reset with `new_password` or revoke every session |
| POST `/api/hub/admin/users/{id}/runtime/{operation}` | Manage a profile by account ID, including before first launch |
| GET `/api/hub/admin/invite-batches`, POST `/api/hub/admin/invite-batches/{batch_id}/revoke` | List invitation metadata or invalidate the unused codes of a batch |
| PUT `/api/hub/admin/budgets/{subject}`, GET `/api/hub/admin/usage` | Configure limits and read the current monthly report |

All `/api/hub/admin` routes require an administrator with control scope. The C# account and budget services are privileged host interfaces. Use `await hub.UpdateUserAsync(id, disabled: true)` to revoke sessions and stop that user's runtime together. The lower-level account method only changes the account and sessions.

Passwords, role changes and account disablement invalidate existing sessions. Logout, expiration and revocation also disconnect active subscribers. An ordinary disconnect leaves a native conversation running. To stop generation, use the native run cancellation endpoint or stop the profile.

## Profiles and streaming

The control database, its SQLite sidecars and the exclusive lock live directly under the Hub root. Each runtime gets `profiles/<generated-profile-id>/`. The Hub rejects symlinked storage paths and nonprivate profile directories. On Unix, new profile directories use mode 0700. On Windows, restrict the root ACL before use. Protect all ancestors from untrusted changes. Stop the Hub before copying the entire directory for a consistent backup. The native schema is independent of the Python Hub database.

A first API request starts a profile on demand. The default capacity is 20 concurrent runtimes. Stop cancels requests and drains each lease before disposal. Restart rotates the API token. Disable persists across process restarts and blocks automatic startup until enabled. Profiles and their data survive shutdown. A failed stop retains the slot and endpoint until cleanup succeeds.

The proxy forwards only the authenticated user's API requests, with a new internal bearer header and selected conditional, agent, range and content headers. It ignores client cookies, forwarding headers and internal tokens. Redirects, system proxies and connection reuse across generations are disabled. The request size cap is 28 MiB, connect timeout is five seconds and the initial response header timeout is 90 seconds including upload. The response streams until completion or cancellation. WebSockets, remote access, upstream browser sessions and arbitrary external destinations are unsupported.

## Organization model budgets

Use `organization`, `default` or an exact user ID as the budget subject. For example, PUT `{"token_limit":100000}` for the organization and `{"token_limit":5000}` for the default member limit. Zero blocks new work. A null limit explicitly permits unlimited use at that level. Send `{"token_limit":null,"inherit":true}` for a member to restore the default. Each member is still subject to the organization limit. The current report includes charged, reserved, actual and conservative totals, member balances, daily charges and per-model usage. The default month boundary is UTC.

Route **every** billable loop through `launch.Wrap(inner, policy)`. A finite limit requires a host-verified `HubBudgetPolicy` whose `MaxTokensPerTurn` bounds all inputs, outputs, tool rounds, context recovery, provider retries and fallback attempts. Restrict its coverage with `Covers`. The host must independently enforce this bound. Never derive verification from the client or a provider's output cap alone. If a safe bound is unavailable, pass no policy. Finite budgets then refuse the turn. Unlimited turns can still record reported usage and estimate incomplete usage.

Both budgets are reserved in one transaction before dispatch. Set `CompleteUsage` only for a loop that emits complete incremental usage for every billable attempt before the corresponding assistant message. Its default is false. Interrupted or uncertain dispatches charge the greater of the reservation and observed use. A verified overrun blocks reuse of an insufficient bound for that provider and model. Startup releases undispatched reservations and conservatively settles orphaned dispatches in their original month. The wrapper cannot meter calls made outside it, prevent an incorrectly verified loop from exceeding a reservation or reconcile invoices from a provider.

## Offline verification

From the repository root, run `dotnet test dotnet/tests/QwenPaw.Hub.Tests -c Release`. The executable xUnit suite can also run directly with `dotnet dotnet/tests/QwenPaw.Hub.Tests/bin/Release/net11.0/QwenPaw.Hub.Tests.dll` after building. The suite uses disposable profiles, a simulated OpenAI-compatible server, in-memory HTTP pipelines and real loopback sockets. The socket tests require permission to bind to 127.0.0.1. They verify independent workspace data and chat histories, credential boundaries, restart, native server-sent events, shutdown and rejection of unapproved providers. On Unix, a subprocess test sends SIGTERM to its own CLI while a completion is streaming and checks cancellation, release of the profile lock and conservative settlement before recovery. No external accounts or model services are needed.
