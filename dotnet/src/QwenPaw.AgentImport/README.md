# Offline Codex and Qoder import

Reference `QwenPaw.AgentImport` from the desktop or CLI host. Authorize the destination agent, require an explicit local folder choice and show a review step. There is no home-directory lookup. Pass absolute paths to a stable, closed export. Keep the export separate from the destination and use a private local temporary directory.

- Use `new AgentSource(ImportProvider.Codex, home)` for the folder containing `sessions`, `archived_sessions` or Codex resources.
- Use `new AgentSource(ImportProvider.Qoder, home, userData)` for the folder containing `projects` and an optional separate directory containing `globalStorage`. Omit the third argument to skip the Qoder UI index and schedules.
- Pass the host's open `PawStore` and an existing agent ID. Imports leave the agent's capabilities, model, tools, connector permissions and instructions unchanged.

## Review and apply

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using QwenPaw.AgentImport;
using QwenPaw.Storage;

public static class ImportBridge
{
    public static ImportReceipt? Review(PawStore store, string agentId, AgentSource source,
        Func<ImportPreview, IReadOnlyList<string>> select, CancellationToken token)
    {
        var importer = new AgentImporter(store);
        var preview = importer.Preview(source, agentId, token);
        var keys = select(preview);
        if (keys.Count == 0) return null;
        return importer.Apply(source, agentId, preview.Fingerprint, keys, token);
    }
}
```

The example shows the two calls in sequence. Preview never changes the source. It initializes the native agent scope token on first use if needed. No dialogue or resource data is saved at this stage. In a desktop host, run the synchronous I/O off the UI thread, return the preview to the UI and invoke apply only after the owner confirms the selected keys. In a CLI, print the fingerprint, warnings and one key per candidate, then accept the reviewed fingerprint and explicit keys in a separate invocation. Neither host should preselect resources.

`ImportPreview.Assets` exposes the kind, opaque key, source ID, name, 256-character excerpt and duplicate flag. Conversations include counts, source archive status and update time. Schedules include the normalized timing and zone when available. Render all values as untrusted text. Keep previews out of logs. `Apply` scans again, verifies the fingerprint and uses the same in-memory data it verified. An unknown, empty or duplicate selection throws `ArgumentException`. A changed snapshot throws `InvalidOperationException`. Review again before retrying.

`ImportReceipt` returns the new `ChatIds`, message count, new `DraftKeys` and `SkippedKeys`. Use `store.Chats(agentId, includeArchived: true)` and `store.History(chatId)` for imported conversations. Show the data from `importer.Drafts(agentId)` separately. Every `SavedDraft` has a key, provider and disabled `Draft`. Use `DiscardDraft(agentId, key)` to delete a reviewed draft. This library has no activation operation.

## What transfers

| Source | Imported material |
| --- | --- |
| Codex | Offline JSONL rollouts, archived rollouts, joined segments and session index titles. Visible user and assistant events are retained. Structured internal, subagent and known automation threads are excluded. |
| Qoder | IDE and SDK JSONL transcripts under projects, with IDE copies preferred. The optional SQLite index supplies history and Quest metadata. Tool-only traces and recognized worker markers are excluded. Qoder cannot always distinguish text-bearing workers from user sessions. |
| Markdown | Standalone skill instructions and curated global or project memory become disabled text drafts. Scripts, plugin-owned skills and internal memory pipeline artifacts stay out. Conservative filtering can also skip Markdown containing URLs, shell fences or apparent credentials. |
| Automation | Codex TOML and SQLite automation definitions, plus Qoder v1 and v2 tasks, become prompt drafts. A cron expression or ISO timestamp is descriptive. Unsupported timing remains unscheduled. |
| Integrations | MCP servers, plugins and marketplaces become identity-only drafts. No commands, arguments, URLs, headers, environment values, plugin code or live registrations transfer. |

Every conversation starts archived. The only persisted messages are plain user and assistant text. Tool calls and outputs are counted where recognized and omitted. No executable tool data, hidden reasoning, system instructions, attachments, provider sessions or project bindings are reconstructed. Unarchiving and using a conversation with a model is a separate host decision. Dialogue, names and authored Markdown can themselves contain secrets or instructions. Review them as private, untrusted data.

## Storage and recovery

- Stable keys include the destination agent ID, provider, normalized home path, asset kind and source ID. Qoder schedule keys also include the chosen user-data root. Moving the source to another folder gives it a new namespace. An existing item is skipped even if the source text changed. The import never merges, replaces or automatically unarchives it.
- The review fingerprint binds the selected roots, provider, target agent and its lifetime scope, normalization version, bytes read and normalized inventory. Changes even to unselected inventory can require a fresh preview.
- A per-agent named mutex serializes cooperating local importers. Route synchronous agent deletion and replacement through the same gate, for example `AgentImporter.CoordinateAgentChange(agentId, () => store.DeleteAgent(agentId), token)`. Keep other writers out during publication. Direct lifecycle changes bypassing the gate can race the chat transaction. There is no distributed lock. The storage importer commits the selected conversations in one SQLite transaction. Drafts are a separate write. If interrupted between writes, repeat the reviewed import. Already committed conversations are skipped. Cancellation is checked during scanning and staging, and immediately before the native transaction. The transaction itself runs to completion.
- Drafts are isolated by the agent's native variable scope. Deleting an agent removes the associated draft setting in the same transaction. Recreating that agent assigns a new scope. Backups and private staging data can contain plaintext. Temporary directories are deleted on normal return and handled errors. An abrupt process exit can leave temporary files.

## Limits and tests

The combined budget is 50,000 enumerated entries, 128 MiB of reads and 250,000 JSONL lines. Individual files are capped at 64 MiB with tighter limits for metadata, JSONL lines and Markdown. Preview admits at most 500 conversations, 50,000 messages, 1,000 drafts and 25,165,824 UTF-16 code units of content. The destination permits 2,000 drafts and 33,554,432 serialized characters. Check warnings for omissions. Use smaller exports for large profiles.

Only explicit regular files under local roots are supported. Linked paths, hard-linked files and special handles are rejected. SQLite snapshots open on private copies with bounded WAL data. The importer does not launch a process, contact an app-server, query a model or access a network service. Use a stable local filesystem and keep other writers out of the selected roots.

Run `dotnet test dotnet/tests/QwenPaw.AgentImport.Tests -c Release` from the repository root. Tests use synthetic profiles and the tracked miniature inventories in `tests/fixtures/portability`. Native file checks were exercised on Linux. Windows and macOS remain unverified.
