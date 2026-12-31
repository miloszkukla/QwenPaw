# QwenPaw.Variables

Manage [tool environment variables](../../../website/public/docs/config.en.md#tool-environment-variables) for one agent at a time. This .NET 11 library supports adding, editing, removing and listing names, explicit connection lookups, and a separate allowlist for shell launches. It leaves the host environment unchanged. Values never appear in the settings list.

## Host contract

Use a dedicated local directory outside agent workspaces, public exports and source control. The caller supplies a dedicated, persistent 32-byte random key from an external key provider. Keep it separate from the directory and restrict it to the authorized host. Pass a stable agent identifier after checking access to that agent. Treat even the variable names as private settings.

```csharp
using var variables = new VariableStore(privateDirectory, agentId, externalKey);
var current = await variables.ListAsync(token);

// Get the new value from a protected input, then clear the field.
var saved = await variables.SetAsync(name, enteredValue,
    expectedRevision: current.Revision, cancellationToken: token);

// Ask for separate permission before sharing a variable with shell commands.
var reviewed = await variables.SelectShellAsync(approvedNames, saved.Revision, token);

// Only after authorizing a specific connector and variable binding.
string? value = await variables.ReadAsync(name, token);
```

- `ListAsync` returns the revision and a sorted, read-only list of `VariableInfo(Name, AllowShell)`. Display a placeholder in the editor. Pass the reviewed revision when applying an edit. A stale revision raises `InvalidOperationException`.
- `SetAsync` saves one value. A new variable starts with shell access disabled. A null `allowShell` preserves an existing selection by name. Passing false revokes it for future launches. Repeating an unchanged operation preserves the revision.
- `UpdateAsync` merges a batch. `ReplaceAsync` requires a revision and removes omitted entries. `DeleteAsync` and `DeleteManyAsync` ignore missing names. A batch that fails validation leaves the previous file intact. The empty catalog retains its revision after the last removal.
- `ReadAsync` returns one string or null. Use it only after authorizing the named connection. Keep that value out of tool results, logs, serialized settings, request URLs, command lines and chat. The library does no provider verification.
- `SelectShellAsync` replaces the allowlist. An empty list revokes all future shell injections. `ShellAsync` snapshots selected names and values. `ShellForAsync` narrows the launch to requested names and rejects any missing or unapproved entry. These methods never read host credentials.

## Child process integration

Authorize the command and its selected variables. Only grant variables to trusted code. The child and any of its descendants can read all supplied values. A shell capable of accessing local files or the network can deliberately disclose them. Output redaction helps with accidental exposure.

```csharp
// Prepare a trusted executable and previously approved arguments in the host.
info.UseShellExecute = false;
info.RedirectStandardOutput = true;
info.RedirectStandardError = true;
info.Environment.Clear();
// Add the platform essentials required by the host shell here.

using var selected = await variables.ShellForAsync(approvedNames, token);
if (selected.Revision != reviewed.Revision)
    throw new InvalidOperationException("Review the updated variable selection.");
selected.ApplyTo(info);

// Launch with the host's normal isolation, time and output limits.
// Drain both streams concurrently. Redact before publishing either stream.
string safeOutput = selected.Redact(stdout, stdoutTruncated);
string safeError = selected.Redact(stderr, stderrTruncated);
```

A snapshot supports one launch. `ApplyTo` requires a prepared child with both output streams redirected and an environment containing only platform essentials. It writes values into the child's environment dictionary. Keep the snapshot alive until both streams have been redacted. Disposal releases the snapshot's references and removes its injected entries from the prepared start information. A change to the catalog affects the next launch. Hosts that use a sandbox launcher must preserve only the cleared, prepared environment. Avoid placing secret values in sandbox switches, shell expansion text or process arguments.

Pass each complete captured stream to `Redact` before logging, streaming to a UI or model, truncating further or combining streams. The redactor covers literal values, overlaps, common URL and JSON escaping and standard and URL-safe Base64. A truncation flag, the workspace truncation marker, unexpected control characters, very many matches or output over one million characters causes the whole stream to be withheld when values are selected. Arbitrary transformations or intentional leaks can evade these checks. Keep the host's generic credential filter enabled.

## Validation and storage

Names use ASCII letters, digits and underscores, start with a letter or underscore, and have a 128-character limit. Identity is case-insensitive across platforms. Changing the spelling of an existing name requires explicit removal and recreation. `VariableStore.IsNameAllowed` checks portable syntax and reserved settings. Platform paths, shell startup, runtime injection, proxy, trust and QwenPaw control settings are reserved. Configure native application settings in their dedicated host controls.

A value must be nonempty single-line text up to 8,192 UTF-8 bytes without control characters. Each agent can store 128 entries in a 256 KiB payload. Up to 32 entries with a combined 24 KiB environment budget can be selected. Bounds and name violations raise `ArgumentException`.

An agent's hashed identifier selects a `.qpv` file and a stable `.lock` file. The store uses the platform HKDF-SHA-256 and AES-256-GCM implementations, an agent-specific context, a fresh 12-byte nonce and a 16-byte authentication tag. Names, values, selections and revisions share the encrypted payload. Writes use an exclusive cross-process lease, an encrypted temporary file and atomic replacement. Lock waits honor cancellation and have a ten-second limit. An incorrect key, tampering or an agent mismatch raises `InvalidDataException`. Preserve the existing file when this happens. Losing the external key prevents recovery.

Unix directories and files require owner-only access and are created with modes 0700 and 0600. The host must provide private Windows ACLs. The store rejects symbolic links and reparse points. Keep the directory and its parents under trusted ownership. Encryption cannot prevent deletion, restoration of an older authentic file or interference from another process running with the same authority. Keep backups private and coordinate restores while the store is closed. Managed strings returned by explicit lookups or supplied to child processes can remain in managed memory until reclamation.

## Offline verification

From `dotnet/`, run `dotnet test tests/QwenPaw.Variables.Tests -c Release`. Tests use deterministic synthetic inputs, temporary files, local child processes and a second .NET process. They cover selections, output handling, storage permissions, tampering, cross-agent replacement, concurrency, cancellation and stale revisions.
