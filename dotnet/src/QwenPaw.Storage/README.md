# Profile storage

`new PawStore(profileRoot)` opens `qwenpaw.db` in a dedicated local directory. The store uses SQLite write-ahead logging, foreign keys, full synchronization and serialized write transactions. Each instance owns a connection. Dispose it when the host stops.

- Save providers before agents, then save chats. Agent and chat provider overrides must exist. Removing an agent also removes its chats, runs and Scroll settings. Removing a referenced provider is rejected.
- Chats retain their agent, storage ID, channel, user, session and parent. Save an updated record to change the title, pin, group, archived state or provider override. The host chooses titles. An active run prevents archiving or deleting the chat or agent.
- Call `SaveRun` before appending its messages. Only one running or waiting run may own a chat. A repeated identical append is harmless. A partial can be updated or finalized using its original chat, run, role and message ID. Terminal runs and completed messages are immutable. After a crash, the host must acquire the chat lease and mark abandoned runs interrupted. The database never replays tools.
- `Rows(chatId, fromSeq, toSeq)` returns inclusive, ascending Scroll positions. Sequences are global and may have gaps. Partial updates preserve positions. `HistoryPage` takes an exclusive message ID and returns older messages in chronological order. `Search` matches literal text in titles and messages, scoped by agent. `Usage` groups run counters by provider and model.
- `Fork` copies a settled prefix, refusing a cut through pending tool results. The child gets a distinct chat, storage and session identity, plus its own history positions. Usage remains with the parent.

## Transfer

When neither a current transcript nor an older Scroll database has the chat, import also checks the registered JSON file in `sessions/<channel>/` and then `sessions/`. Both AgentScope 1.x memory tuples and 2.x state contexts are supported. The registry determines the owner, even if a different session ID appears in the file. Unregistered files and private runtime hints are ignored. Duplicate sanitized filenames with ambiguous ownership stop the import. Synthetic continuation messages remain in their originating turn. Old Scroll banners are rebuilt from native state.

`Backup(newFilePath)` writes a standalone, consistent SQLite snapshot. `Restore(trustedFilePath)` replaces the idle database in a single transaction after checking the snapshot. Close other hosts before a restore and run the usual recovery on startup. Backups contain conversations, attachments and settings in plaintext. Keep them private. Workspace files, checkpoints and external credentials are separate.

`ImportUpstream(workspacePath, agentId)` reads an upstream agent directory containing `chats.json` or `history.db`. Select an existing native agent. Close the upstream app for a stable snapshot. The importer stages private read-only copies of SQLite databases and any committed WAL pages. It never writes to the original workspace. Imports are atomic, and existing conversations are skipped.

The importer reads the version 1 registry, catalog bindings and current QPCE transcripts, including ordered content, inline media, raw Scroll headline markers, tool exchanges and per-turn usage. It omits superseded messages, system instructions and progress events. External media remains text. Running upstream turns become interrupted. For older Scroll databases it reads user, assistant and tool rows belonging to the selected agent ID or without an owner. Sessions missing from the registry receive a local chat. An ambiguous legacy session or mismatched transcript owner aborts the import. Upstream plugin state, provider credentials and runtime snapshots are outside this migration.
