# Workspace checkpoints

`WorkspaceCheckpoints` captures the working files of one host-authorized workspace and session. The host chooses the physical workspace, a separate private storage directory and a stable session key. Use separate keys for different chats or agents when their timelines must be isolated. Session keys and workspace identities are hashed before use as directory components. File checkpoints exclude runtime databases, conversations, memory, agent configuration and the generated or private paths listed by `WorkspaceFiles`.

## Host integration

```csharp
var service = new WorkspaceCheckpoints(agentRoot, checkpointStorage, sessionKey, workspaceGuard);
var saved = await service.SnapshotAsync("Before refactoring", token);
var timeline = await service.TimelineAsync(limit: 20, cancellationToken: token);
CheckpointRestorePreview preview = await service.PreviewRestoreAsync("#1", token);
```

Show the preview and ask the user to select files. Each `FileChange` has the target state in `Before` and the live workspace state in `After`. An added file exists only in the live workspace. Restoring it would remove that file. Keep deletion approval separate and show exactly which files will be removed. Reuse the same preview for confirmation.

```csharp
CheckpointInfo recovery = await service.RestoreSelectedAsync(
    preview, selectedWorkspacePaths, allowDeletes: userConfirmedRemovals, cancellationToken: token);
```

The existing `ListAsync`, `DiffAsync`, `SnapshotAsync` and `RestoreAsync` APIs remain available. Direct `RestoreAsync` expects a complete ID and treats the exact list of changes as explicitly approved, including any removals. The host can use `IWorkspaceGuard.QuiesceAsync` to pause application writers during scans and restores. The operation checks current hashes and permissions against the preview before publishing a recovery checkpoint. It rechecks each destination and verifies each payload during restore. Cancellation is observed before file application starts. If an operation fails, the service uses its recovery archive to undo earlier writes.

## Timeline and target selection

- `TimelineAsync` returns the newest entries first, with one-based indexes, type, active head, parent ID and stored byte size. The default limit is 20 and the maximum is 200. `ListAsync` returns the full list of original `CheckpointInfo` records.
- `ResolveTargetAsync` accepts full IDs, unique hexadecimal prefixes of at least seven characters, exact names, `HEAD`, `#1` or short numeric indexes. Ambiguous names or prefixes fail. Selectors never become filesystem paths.
- `PreviewRestoreAsync` resolves the selector once and returns the full ID with the diff. A new snapshot can change `#1` without retargeting the existing preview. The selected ID becomes the active head on successful restore, even for a partial restore. The head records the chosen target and does not guarantee byte-for-byte equality with every live file.

## Automatic snapshots

Automatic capture starts disabled. Settings are persisted per session. Update them only from a trusted host action.

```csharp
var options = await service.GetOptionsAsync(token);
await service.SetOptionsAsync(options with { Automatic = true, MaxAutomatic = 100 }, token);
CheckpointInfo? capture = await service.TryAutoSnapshotAsync(userText, token);
```

Call `TryAutoSnapshotAsync` after successfully saving an interactive response. The query only detects slash commands. No query text is stored in the checkpoint settings or archive label. Disabled capture, slash commands, superseded requests and unchanged file states return null. The default 1.5-second debounce waits outside the workspace lock and uses a shared request marker. Newer requests, manual snapshots, restores and settings changes supersede pending work. A zero delay captures immediately. The host should observe the task and handle lock contention.

Automatic retention keeps the newest 20 captures and captures from the past seven days by default, up to 100 automatic snapshots. The hard limit takes priority over count and age settings and may be configured from 1 to 10,000. Retention runs when a changed automatic snapshot is published. Only automatic snapshots are eligible. Manual snapshots, the active head and pre-restore recovery archives are protected from automatic pruning. The limit concerns snapshot count. Plan storage capacity for the size of the working files.

## Explicit cleanup and reset

Call `PreviewCleanupAsync(compact, token)` or `PreviewResetAsync(token)`. Display `Remove`, `Kept` and `Bytes` before requesting confirmation. Apply the same mode and exact preview token through `ApplyCleanupAsync(plan.Token, plan.Compact, token)` or `ResetAsync(plan.Token, token)`. Both return the number of removed snapshots. Never automatically repeat a destructive operation after a stale preview.

- Ordinary cleanup applies count and age retention and may remove recovery copies older than `PreRestoreDays` (seven by default). Compact mode also removes automatic snapshots outside the active head regardless of age or count. Neither mode removes manual snapshots or the active head.
- Reset clears the current session's verified history, including manual snapshots and recovery copies, and restores default options with automatic capture off. Other sessions, unrelated files, folders and the live workspace are left alone.
- Tokens are change detectors. Authorization and confirmation remain host responsibilities. Changes to the session, mode, settings, automatic request marker, inventory or candidate set invalidate a preview. Cleanup moves eligible archives to fresh names under the same checked directory, verifies every member's digest and rolls back staged moves on errors before committing metadata. An abrupt shutdown during cleanup can leave `.pending-<nonce>-<id>.tmp` files. Preserve them for recovery. Never recursively delete the storage tree.

## Storage and verification

Archives retain the original ZIP layout, manifest fields and SHA-256 ID rules. A private `.native-checkpoints-v1.json` sidecar tracks settings, automatic IDs and lineage. Existing ZIPs without a sidecar are treated as manual or pre-restore according to their original manifest. Parent links for older archives use chronological order. Exclude sidecars, temporary files and `active.lock` from portable backups, since relocated archives have new IDs.

One nonblocking file lock per workspace serializes checkpoint operations across all its sessions and local processes. Interactive operations report contention immediately. Automatic captures retry a busy lock for up to two seconds, honor cancellation and recheck the latest pending marker. Persistent contention raises `IOException`. On Linux, checked directory handles, procfs, no-follow opens, regular-file checks, hard-link rejection and flock protect local storage. Other platforms use managed directory, reparse-point and file sharing checks. Use private directories and trusted local filesystems. The lock coordinates participating hosts and does not prevent independent applications from changing the workspace.

Run `dotnet test dotnet/tests/QwenPaw.Checkpoints.Tests -c Release` with .NET 11. The tests create isolated temporary workspaces and run a second .NET test process for capture, lock contention and reset.
