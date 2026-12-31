# Native mobile enrollment and relay

## Desktop and CLI

**Connections → Mobile** starts disconnected. Configure `QWENPAW_MOBILE_KEY` with 32 random bytes encoded in Base64 from a private secret store. Keep the same value between launches and outside the profile. Install a supported libsodium library for node proofs. The HTTPS account origin defaults to `https://platform.agentscope.io`. The WSS relay defaults to the same host and port. Set `QWENPAW_PLATFORM_URL` and `QWENPAW_RELAY_URL` to the two trusted origins for your deployment before enrolling. The client refuses a relay ticket for another origin.

1. Choose **Enroll this computer** and finish the browser sign-in. A short-lived listener accepts only the expected nonce and state on a literal loopback address. If account sign-in completed but registration failed, check the node quota and use **Retry enrollment**.
2. Choose **New mobile chat** and a model. Select **Share** on the chat you want to expose. This permits reading its transcript, sending text to the provider and stopping its exact active run. Provider usage applies. Each connection shares one dedicated conversation. No other desktop or mobile chats, workspace context, agent instructions, fallback models, attachments, slash commands, tool access or automatic memory are shared. The desktop displays the mobile transcript as read-only.
3. For an unsigned phone, **Sign in on a phone** displays a short-lived QR code rendered locally. This signs the phone in to the **full Platform account**, including other cloud workspaces. Scan only on a trusted device. Continue there, then confirm the matching digits on the computer. Cancelling an unfinished request attempts to invalidate it.
4. Choose **Stop sharing** to end the connection and stop a pending mobile turn. Connections also end on exit. Select **Disconnect node** to remove the local binding and request remote cleanup. Check the Platform node and session lists if the server does not confirm cleanup.

The CLI supports the same steps. Use one process at a time for the protected binding. Finish the optional phone login before starting the long-running connection.

```sh
qwenpaw mobile status
qwenpaw mobile enroll "My computer"
qwenpaw mobile new qwenpaw-local "Phone notes"
qwenpaw mobile list
qwenpaw mobile login
qwenpaw mobile connect CHAT_ID
```

Press Ctrl+C to stop sharing. Use `mobile bind` to retry an incomplete registration, `mobile logout` for the Platform session or `mobile revoke --confirm` to remove the node. Redirection is disabled for phone sign-in to keep the single-use QR code out of logs. State under `mobile/` is excluded from profile exports. The SQLite chat and request receipts are local data. Protect exports that contain mobile conversations. A receipt is committed before the model starts, so replays after restart are refused even if the answer was interrupted. Send a new message to retry.

This is a restricted implementation of the upstream protocol. Live Platform and phone compatibility remain unverified. Some Platform versions may require additional Console routes that this client rejects.

## Library

Reference `QwenPaw.RemoteAccess` in the host. This optional library has no listener, generic HTTP forwarder, command executor or local API token. Construct one `RemoteAccessClient(Uri platformOrigin, Uri relayOrigin, string directory, string profileId, ReadOnlySpan<byte> protectionKey)` per trusted profile. Use independently configured HTTPS and WSS origins, a private, dedicated state directory, an immutable profile identifier and a random 32-byte key supplied by the host's secret store. Keep that key outside the directory. An instance holds the exclusive binding lock until `DisposeAsync()`.

## Host contract

- `Status` reports redacted enrollment, login, relay and recovery state. Construction and status checks do not contact the platform.
- `BeginEnrollmentAsync(string name, Uri callbackOrigin, CancellationToken ct)` returns a `RemoteEnrollment` with an expiring `AuthorizationUrl`. The host owns the local callback. Forward the returned `/callback/{nonce}`, state and authorization code to `CompleteEnrollmentAsync(string nonce, string state, string code, CancellationToken ct)`. No account is created automatically.
- `CreateMobileLoginAsync(ct)`, `GetMobileStatusAsync(requestId, ct)`, `ApproveMobileLoginAsync(requestId, verificationCode, ct)` and `CancelMobileLoginAsync(requestId, ct)` handle a single explicit QR handoff. Its URL is a sensitive single-use credential. The upstream grant can sign the phone into the entire Platform account.
- `RunAsync(IEnumerable<string> allowedAgentIds, RemoteChatHandler handler, CancellationToken ct)` opens one authenticated outbound connection. `RemoteChatHandler` returns `ValueTask<RemoteChatResponse?>`. Return null to reject. The host must authorize the enrolled account, agent, chat and exact run, restrict output and disable tools and command handling for remote prompts.
- `RevokeAsync(ct)` fences local work and removes the binding before remote cleanup. Its Boolean result indicates remote confirmation. `LogoutAsync(ct)` ends only the Platform account session.

## One authorized chat

The host supplies a pre-enrolled client and one grant from its own access policy. Here the only operation allowed is reading the running flag for a particular chat. The lookup delegate must use that profile's data store and check that the grant is still valid. Return `null` for any other request. A host without a chat policy can pass `(_, _) => ValueTask.FromResult<RemoteChatResponse?>(null)` to deny every request.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using QwenPaw.RemoteAccess;

public static class RemoteStatusHost
{
    public static Task ServeAsync(RemoteAccessClient client, string assignedProfile,
        string assignedAccount, Guid assignedNode, string assignedAgent, string grantedChat,
        Func<string, CancellationToken, Task<bool>> isRunning, CancellationToken stop)
    {
        return client.RunAsync([assignedAgent], async (request, ct) =>
        {
            if (request.ProfileId != assignedProfile || request.AccountId != assignedAccount ||
                request.NodeId != assignedNode || request.AgentId != assignedAgent ||
                request.Operation != RemoteChatOperation.ReadStatus || request.ChatId != grantedChat)
                return null;

            bool running = await isRunning(grantedChat, ct);
            return RemoteChatResponse.Json(new { running });
        }, stop);
    }
}
```

The binding supplies the account, node and profile. The relay supplies the request ID, operation, agent and chat parameters. Agent matching is ordinal and case-sensitive. The list must be nonempty. The relay does not establish a separate trusted identity for each phone. Hosts needing device-specific grants should decline these requests.

## Enrollment and mobile handoff

1. After an explicit owner action, reserve a loopback callback on a literal HTTP origin such as `http://127.0.0.1:8123`. Use a free port, validate the callback host, path and individual parameters, and suppress request logging. Pass only the origin to `BeginEnrollmentAsync`. Show the authorization URL to the local owner. This uses S256 PKCE and the upstream `platform:control` scope.
2. Within ten minutes, pass the final path segment, returned state and code to `CompleteEnrollmentAsync`. A successful exchange consumes the pending login. Starting a new login replaces the previous pending attempt. Call `CancelEnrollmentAsync` to discard it. Close the host callback after this step.
3. Check `Status.Enrolled` before connecting. A new sign-in registers the node with its Ed25519 public key. If sign-in succeeded but the enrollment challenge failed before registration, `BindAsync` can resume. An existing binding accepts only its original account.
4. Only when the owner requests phone access, show the sensitive `RemoteMobileLogin.Url` as a local QR code. The fragment at `/m/?node_id=…#ticket=…` contains a one-time ticket. Never send this URL, OAuth parameters, verification codes, tokens or proofs to telemetry or the chat handler. Treat the displayed device name as untrusted text.
5. Poll the returned request ID through `GetMobileStatusAsync` until expiry or cancellation. For `claimed`, have the owner compare the six digits on the intended phone and confirm explicitly. Approval rechecks the current code and sends at most one approval per request, even after an uncertain response. Poll for `approved` and `exchanged`, or cancel with `CancelMobileLoginAsync`. The client retains one pending mobile request in memory. Restarting loses that handle. The server controls expiry and any already exchanged session.

## Accepted relay operations

Only binary version 1 frames for schema 1 `console.request` can invoke the callback. These paths are protocol values inside JSON. The library never sends them to a local web server.

| Operation | Method and path | Permitted arguments |
| --- | --- | --- |
| `ListChats` | `GET /chats` | None. Filter every row by the local grants. |
| `ReadChat` | `GET /chats/{id}` | Optional `full_history=false` |
| `ReadMessages` | `GET /chats/{id}/messages` | Optional `limit` from 1 through 100 and one of `before` or `before_message_id` |
| `ReadStatus` | `GET /chats/{id}/status` | None |
| `SendText` | `POST /console/chat` | One existing chat ID and one user text input |
| `StopRun` | `POST /console/chat/stop` | Both `chat_id` and `expected_run_id` in the query |

For example, `{"method":"GET","path":"/chats/c/status","agent_id":"work"}` requests a status. Omitting `agent_id` selects `default`. The optional `query` is a separate string without a leading question mark. IDs accept ASCII letters, digits, dot, underscore, colon and hyphen, up to 200 characters, excluding dot and double-dot. Only restricted lowercase `content-type` and `accept` headers are accepted.

For a send, the `body` field holds standard canonical Base64 of JSON such as `{"chat_id":"c","input":"Hi"}`. Exactly one of `chat_id` or `expected_chat_id` is required. Input may also contain one user message with string content or one text part. An optional relay `run_id` must match this node. Unknown fields, slash commands, file attachments, tool options, caller credentials and unsupported routes are refused. The host must enforce a text-only execution policy, validate the chat grant on every call and atomically compare the current run before stopping it. Use durable request deduplication for effects across connections.

`RemoteChatResponse.Json(value)` produces JSON. To stream, construct `RemoteChatResponse(status, contentType, body, runId)` with an `IAsyncEnumerable<ReadOnlyMemory<byte>>` and optional run ID. Use `text/event-stream` for SSE. The only optional response header is `x-qwenpaw-run-id`. Limit and sanitize host output before serialization. A null result maps to `UNSUPPORTED_OPERATION`. Exceptions expose only a generic failure on the wire.

## Connection and storage limits

- One explicit `RunAsync` uses a proof-bound one-time ticket. The returned WSS destination must match the configured relay host and port. Redirects, proxy credentials and cookies are disabled. HTTP requests have a 15-second deadline and 256 KiB response limit. There is no automatic connection, retry, listener or tunnel.
- A four-byte big-endian header length precedes at most 64 KiB of JSON metadata and 64 KiB of data per frame. The connection accepts up to 32 simultaneous streams, 4,096 distinct admissions and 16 MiB aggregate buffered input. Chat envelopes are limited to 256 KiB, decoded bodies to 64 KiB and user text to 32 KiB of UTF-8.
- Responses allow 16 MiB per stream with eight initial data credits and one credit per window update. Streams have a five-minute deadline, fragmented messages have 30 seconds to finish and writes have ten seconds. The five-second hello reports empty run and completion lists. The library does not reconstruct background work on reconnect.
- Propagate cancellation to the handler and response iterator. Canceling a stream detaches the response. A separate authorized `StopRun` is required for independent host jobs. Slow asynchronous handlers have a two-second grace period before the connection is canceled. The library cannot terminate uncooperative host code. Drive shutdown from outside the handler.
- Install a trusted native libsodium library for Ed25519 proofs. The loader tries `libsodium.so.23`, `libsodium.so.26` or `libsodium.so` on Linux, `libsodium.dylib` on macOS and `libsodium.dll` on Windows. Missing support fails closed.
- The vault authenticates its format, profile and both origins with AES-256-GCM. Keep the parent directory under exclusive host control. Linux uses descriptor-relative access with private permissions, link checks, locking and durable replacement. The portable implementation requires a trusted parent throughout its lifetime. Windows and macOS paths were not runtime-tested. An old valid backup can still decrypt, so protect the vault and key from rollback together.

## Recovery and revocation

The client writes a recovery marker before consuming registration or a rolling node nonce. A lost reply leaves `Status.RecoveryRequired` set and prevents automatic reuse. If only saving the receipt failed, correct the storage problem and call `RetrySaveAsync` on the same client. Otherwise disconnect and reconcile the node with the account administrator before enrolling again. An uncertain session refresh clears the stored login. Reauthenticate with the same account.

`DisposeAsync` stops the connection and releases the lock, retaining the encrypted binding. `LogoutAsync` removes the Platform login while retaining the node and its independent relay access. Use `RevokeAsync` to terminate remote access. It cancels local work and removes the local binding even if the caller has canceled remote cleanup. A local deletion failure throws. A false result means the server did not confirm all cleanup, for example after logout or a network failure. Check the Platform node and session lists separately in that case. Disconnecting a node does not guarantee revocation of phone sessions that were already exchanged.

## Offline verification

Run `dotnet run --project dotnet/tests/QwenPaw.RemoteAccess.Tests -c Release` from the repository root with .NET 11 and libsodium available. Tests use disposable state directories, a synthetic HTTP handler, an in-memory WebSocket peer and a known-answer Ed25519 proof. They do not authenticate with a real service. To exercise a real signed-in Codex model over the simulated relay, set `QWENPAW_TEST_MOBILE_CODEX=1` for the `SelectedConversationStreamsThroughTheOutboundRelay` test. This opt-in consumes model usage and uses a random synthetic message. It does not enroll a real node.
