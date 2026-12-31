# Interactive OAuth in native hosts

`OAuthClient` runs an explicit sign-in for a selected agent and source. The host chooses the registered client, browser, prompt surface and token store. This library never launches a browser on its own. It reads no credentials from a browser, a provider environment variable or an existing CLI account. Codex remains with the official Codex CLI.

## Browser sign-in

```csharp
var client = new OAuthClient(new MemoryTokenStore());
var account = OAuthOptions.OpenRouter(agentId, sourceRevision: sourceRevision);
var status = await client.SignInAsync(account, openBrowser, cancellationToken);

using var http = new HttpClient(client.CreateHandler(account));
var loop = new AgentLoop(http);
```

The example uses `QwenPaw.Authorization` and `QwenPaw.Providers`. Supply `openBrowser` as a trusted `Func<Uri, CancellationToken, Task>` that opens the system browser and returns once launched. Keep the HTTP client alive throughout the turn. Use a provider profile with the matching base URL and no `KeyVariable`. Each account needs its own handler. Route fallback providers through their own client.

[OpenRouter](https://openrouter.ai/docs/guides/overview/auth/oauth) uses a distinct PKCE exchange for a persistent API key. Its callback carries a random path component for the current attempt. The host must accept an ephemeral loopback port and callback path. Ordinary public clients use an authorization code, S256 PKCE, a unique state and an exact loopback callback. If an issuer requires a registered port or path, set `CallbackPort` or `CallbackPath`. The listener binds to the IPv4 loopback address, with IPv6 loopback as a fallback. It closes after the attempt.

## MCP resources

```csharp
var connection = OAuthOptions.Mcp(agentId, sourceId, resourceUri,
    clientId: registeredPublicClientId, scope: "tools:read",
    trustedIssuer: issuerUri, sourceRevision: sourceRevision);
await client.SignInAsync(connection, openBrowser, cancellationToken);
using var http = new HttpClient(client.CreateHandler(connection));
```

Use the exact HTTP MCP endpoint as `resourceUri` and the scopes supported by that server. A bearer challenge or protected-resource metadata leads to authorization-server discovery. OAuth metadata and OpenID discovery are supported. The resource must match exactly. A separate issuer origin must be explicitly pinned. Token, authorization and registration endpoints must share the issuer origin. Where a server supports public dynamic registration, omit `clientId` and explicitly set `allowDynamicRegistration: true`. Registration requests use the loopback redirect for that attempt. Client-secret registration is unsupported.

MCP includes the resource indicator at authorization, exchange and refresh. Only requests to the exact resource may use its token. A custom transport may call `await client.ResolveBearerAsync(connection, destinationUri, cancellationToken)` immediately before sending a request. Treat the returned value as a secret, disable redirects, validate the actual destination and avoid ambient credentials. Prefer `CreateHandler` where the transport accepts a dedicated HTTP handler.

## Other public providers and device sign-in

```csharp
var key = new OAuthKey(agentId, sourceId, apiBaseUri, OAuthPurpose.Provider, sourceRevision);
var provider = new OAuthOptions(key, ClientId: registeredPublicClientId,
    TrustedIssuer: issuerUri, Scope: requestedScopes);
await client.SignInDeviceAsync(provider, showDevicePrompt, cancellationToken);
```

Provide the public client ID registered for your application. Use `SignInAsync` for browser authorization. Device authorization requires an advertised device endpoint. The host receives a `DevicePrompt` with a verification URL, short user code, optional complete link and expiry. Display it privately and allow cancellation. The polling credential stays inside the client. Polling observes the interval, expiry, server slowdown requests and transport backoff.

A trusted `OAuthServer` can replace metadata discovery for explicitly configured endpoints. Set `SupportsS256` only after confirming support. `VerificationOrigin` pins a distinct device verification site. `IncludeResource` sends the provider resource indicator. `DevicePkce` is an optional extension for servers that document it. Neither option is required for ordinary device authorization. This library supplies no third-party client IDs or private provider sign-in protocols.

## Account lifetime

- Set `OAuthKey.AgentId` and `SourceId` from the host's trusted account selection. `StableId` covers both IDs, the absolute resource URI, purpose and source revision. Advance the revision if a source changes ownership or trust settings. Sign out the old key before retiring it.
- `StatusAsync` reads local state without network access. `Authorized` reflects current validity. An expired grant with `CanRefresh` can still be resolved. Requests refresh within 30 seconds of expiry. Concurrent requests share a refresh within one client. An invalid refresh grant removes the stale local credential.
- `SignOutAsync` advances the revision even for an absent grant, so older interactive responses cannot restore it. Sign-out is local. Revoke a remote grant or OpenRouter key at the issuer when needed.
- `OAuthException.Failure` classifies sanitized errors. A concurrent change can return `Changed`. Re-read status before starting another operation. Pass cancellation tokens to all calls and dismiss prompts on cancellation.
- The HTTP handler accepts the provider base path and descendants on the same origin. MCP uses exact matching. It rejects redirects and competing credential, cookie and host headers. Endpoints require HTTPS except literal HTTP loopback addresses. The transport bypasses proxies and cookies. Discovery and token responses are limited to 256 KiB and 15 seconds per request. Each interactive attempt is limited to 10 minutes.
- Only allow the host to choose trusted resource and issuer URLs. The module permits explicitly configured private services. It is unsuitable for automatic sign-in from arbitrary chat content.

## Storage

`MemoryTokenStore` forgets credentials on exit. A host may implement `IOAuthTokenStore` using an operating-system vault. Read a `TokenSnapshot` and atomically compare the expected revision on every write. Advance it on every successful write, including a null grant. A missing record starts at revision zero. `OAuthGrant` excludes both token fields from ordinary JSON and redacts its string representation. A custom vault must explicitly protect and map the secret fields.

For opt-in local encrypted persistence, load a dedicated random 32-byte key from a separate protected source. Retain the same key across launches. Never use a password directly or store the key beside the entries.

```csharp
static EncryptedTokenStore OpenStore(string directory, byte[] key)
{
    try { return new EncryptedTokenStore(directory, key); }
    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
}

using var store = OpenStore(privateDataDirectory, keyFromVault);
var client = new OAuthClient(store);
```

The store copies the key. Dispose it after all clients have stopped using it. Each revision uses [AES-256-GCM](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.aesgcm.encrypt?view=net-11.0) with a fresh 12-byte nonce, a 16-byte tag and versioned associated data bound to the complete stable key. The encrypted payload includes the revision and any grant. Null grants persist as encrypted sign-out records. The store clears temporary plaintext buffers and its key on disposal. Managed token strings may remain in memory until garbage collection.

Use a dedicated local directory outside agent workspaces. Its path must have no symbolic links or reparse points. Newly created directories use Unix mode 0700 and files use 0600. Existing group-writable or world-writable store directories and non-private files are rejected on Unix. On Windows, restrict the directory ACL to the account running the host. A persistent lock file serializes cooperating processes while they read the revision, check it and atomically replace an entry in the same directory. Waiting is cancellable and bounded to 10 seconds. Keep the lock file and sign-out records in place.

Authentication failures, malformed entries and unsafe files produce `Storage` and do not silently reset the revision. A valid key is required to recover existing entries. This design assumes a trusted local filesystem with working exclusive file sharing and atomic rename. It cannot stop an attacker who controls the host, key or directory from deleting data or restoring an earlier valid snapshot. A shared network filesystem and cross-machine refresh coordination are outside its scope. Separate processes can race at the issuer before a local compare-and-exchange completes. Use one client per host to coordinate refreshes.

## Verification

Run `dotnet test tests/QwenPaw.Authorization.Tests -c Release` from the `dotnet` directory. Tests use synthetic grants, local HTTP listeners, private temporary directories and scripted transports. They require no account or external sign-in. Live provider and third-party consent flows remain unverified.

Protocol references include [MCP authorization](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization), [native app redirects](https://www.rfc-editor.org/rfc/rfc8252.html), [device authorization](https://www.rfc-editor.org/rfc/rfc8628.html), [resource indicators](https://www.rfc-editor.org/rfc/rfc8707.html) and [protected resource metadata](https://www.rfc-editor.org/rfc/rfc9728.html).
