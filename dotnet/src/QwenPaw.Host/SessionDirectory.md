# Sessions

Use the owning agent ID from the selected profile for every operation. Keep the
returned snapshot with the selected row. Discard selections after switching
agents or tabs. Require an explicit owner decision before deleting rows.

## Find conversations

```csharp
var page = await host.Store.ListSessionsAsync(new SessionQuery(
    agentId, Archived: false, Name: "release", UserId: "anne",
    Channel: "console", Offset: 0, Limit: 25), cancellationToken);
var current = await host.Store.GetSessionAsync(agentId, chatId, cancellationToken);
```

`ListSessions` and `GetSession` offer the same synchronous API. Use the async
methods in desktop code. Storage reads each page in a separate SQLite snapshot.
Cancelling a read leaves writes on the main connection alone. A direct lookup
returns null for a missing ID or a conversation belonging to another agent.

- `Archived` selects exactly one tab. `Name` and `UserId` use literal, ordinal
  case-insensitive substring matching. `Channel` is an exact match. Filters
  accept up to 256 UTF-16 code units each. Empty filters are ignored.
- The zero-based offset skips matching rows. Page sizes range from 1 to 100.
  Sort by `SessionSort.Updated` or `SessionSort.Created` in either direction.
  Both tabs default to latest update first. Native chats store no separate
  archive date. Ties use ascending chat ID. Refresh pages after concurrent edits.
- `Total` counts all matches for the selected tab. `ActiveCount`, `ArchivedCount`
  and `Channels` cover the entire selected agent. The channel list contains up
  to 500 distinct names. Exact filters work beyond this list when
  `ChannelsTruncated` is true.

## Review a change

Each `SessionSnapshot` exposes the chat, message count, running state and an
opaque `Revision`. Two processes using the same profile path see the same token
for unchanged content. The digest covers the profile path, chat record, run
records, message positions, run associations, message bytes and received-file
inventory. A partial response edited in place invalidates a review even if the
row count, byte length and timestamp stay the same. Only conversations on the
requested page are hashed. Messages are streamed in chunks, and runs are read
one at a time. Reading time scales with the selected histories.

For a CLI confirmation, compare each explicitly supplied ID and revision with
the current result of `GetSession`. Reject missing or mismatched rows. Never
substitute a newer revision for the one the owner approved. The host checks
again in the write transaction so a change after lookup can still stop the edit.

- `host.RenameSession(agentId, reviewed, name)` accepts a nonblank, single-line
  name of at most 200 UTF-16 code units. Unarchive a session before renaming.
- `await host.SetSessionArchivedAsync(agentId, reviewed, archived)` closes
  external sessions on archive and retains the standard cloud grant cleanup.
- `await host.DeleteSessionsAsync(agentId, reviewedRows, cancellationToken)`
  requires 1 through 100 unique reviewed rows. A single selected row uses the
  same route. A malformed list or a duplicate ID rejects the entire request.

The host reserves each idle conversation and holds its workspace lease. Active
runs, pending tool approvals, live background tools and conflicting workspace
operations block changes. `Running` displays the durable run state. The host
checks the additional leases and tools at action time.

## Read deletion results

Deletion runs one row at a time. Each result contains the chat ID, status and
display message in request order. Keep failed selections visible. Remove a row
from the UI or discard queued input only when `Deleted` is true.

| Status | Meaning |
| --- | --- |
| `Deleted` | SQLite committed the deletion. Show the warning when `CleanupIncomplete` is true. |
| `Changed` | Review the conversation again before requesting deletion. |
| `Busy` | Wait for the active operation to finish or cancel it separately. |
| `Missing` | The ID no longer resolves for this agent. |
| `WrongAgent` | The reviewed snapshot belongs to another agent. |
| `Failed` | The operation failed before a confirmed deletion. Refresh the list. |
| `Cancelled` | Cancellation skipped this row before it started. |

Cancellation before the batch throws. Once a row starts, the host finishes
that row and its cleanup before skipping any remaining rows. Each successful
delete removes the chat, messages, run accounting and associated settings.
Reviewed deletion verifies and commits the database change before closing
browser and external sessions, clearing proactive and advisor state, deleting
received copies and detaching the channel destination. A rejected review or
rolled-back write leaves those resources untouched. Filesystem cleanup is
separate from the SQLite transaction. If a cleanup step fails, the host still
tries the remaining steps and reports a warning. A process exit after commit
can also leave files on disk.

Use the host API for desktop and CLI actions. The storage methods cover only
the database portion. The existing `DeleteConversationAsync(chatId)` path
retains its original cleanup-before-delete order for existing callers.
