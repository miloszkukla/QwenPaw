# Profile transfer

Run these commands from the dotnet directory. Substitute your own paths. Choose a new archive filename and a new destination directory under an existing parent. Stop background work and close writers before exporting. A profile containing active runs, tasks or running schedules must settle or recover first.

## Back up a native profile

```sh
dotnet run --project src/QwenPaw.Cli -- --profile ./current profile export ./snapshot.zip
dotnet run --project src/QwenPaw.Cli -- profile verify ./snapshot.zip
dotnet run --project src/QwenPaw.Cli -- profile restore ./snapshot.zip ./reviewed
```

Keep the SHA-256 printed at export somewhere separate and trusted. Verification checks the archive contents and reports their digest. Anyone able to replace a ZIP can also replace the manifest it contains. The digest of an unknown archive alone cannot establish its origin.

**The archive is private, unencrypted data.** It contains chat history, attachments, settings, workspace documents, checkpoint contents, scheduled prompts, inbox messages, traces and task artifacts. These may contain sensitive text. Keep the ZIP under the same access controls as the profile.

Restore defaults to a restricted configuration. The new profile selects the local model, removes remote provider configuration, external project bindings and integration settings, disables tools, shell access and enabled skills, and pauses jobs. Review instructions and data before using them with a model. To preserve the original configuration for a backup you trust, supply the independently recorded export digest.

```sh
dotnet run --project src/QwenPaw.Cli -- profile restore ./snapshot.zip ./restored "$TRUSTED_EXPORT_SHA256"
```

The archive covers native managed data in `qwenpaw.db`, `inbox.db`, `jobs.json`, recognized agent workspaces and their checkpoints. Export reports excluded paths. Environment secrets, credential files, model downloads, executables installed under `models`, live locks, logs and external project contents are outside the archive. Credentials referenced by environment variable name must be available separately. Remove inline credentials from endpoint URLs and connector arguments before exporting. Guarded filenames cannot detect all secrets in user content.

Version 1 archives also cover Creator projects, revisions, review proposals and media, analysis snapshots and saved query results, goal and mission journals, and Kanban cards and attempts. Verification checks the declared files and their contents against each owning agent or conversation. It validates analysis data without replaying queries and checks Creator history without rendering anything. Stop live loops before backup. The reports expose `CreatorProjects`, `DataSets`, `AnalysisResults`, `Loops` and `KanbanCards`. Earlier version 1 archives can omit these areas.

Restricted restore pauses ready loops, holds queued cards for review, clears Creator and Data chat grants, and explicitly selects no persona documents. It turns off automatic memory and onboarding. Advisor data and settings, runtime binaries, caches and checkpoint automation settings stay out of exports. Restored checkpoints are manual even with a trusted digest. Re-enable automation only after reviewing the new profile.

To create a smaller backup in C#, call `ProfileArchive.ExportAgents(profileRoot, archivePath, ["writer", "editor"], cancellationToken)`. It includes the selected agents’ workspaces, chats, referenced providers, schedules, checkpoints and application data. Shared inbox history, global settings, unassigned cards and cards referencing excluded agents are omitted. Queued work requires review. Export compacts the filtered conversation database so deleted pages do not retain excluded records. The same verification and fresh-directory restore calls work for these archives.

SQLite coordinates native snapshots with other connections. Source inventory checks reject detected concurrent changes. Checkpoints are verified and rebound to each new workspace path, which changes checkpoint IDs. Restore writes private staging files, validates the manifest, database schemas and ownership, and moves the staged profile into place only after success. No existing profile is replaced. Limits are 100,000 entries, 8 GiB per file, 16 GiB total and a 32 MiB transfer manifest. Allow temporary disk space for the archive, expanded profile and database verification.

### Shared skill pool

A full export includes the [shared skill catalog](../QwenPaw.Market/SkillPool.md) in `.qwenpaw/skill-pool-v1`. The report counts published entries in `SharedSkills` and earlier revisions in `SharedSkillRevisions`, including history retained after removal. Earlier version 1 archives without a pool still restore. `ExportAgents` omits the entire shared pool even when every agent is selected. An installed copy in a selected agent’s workspace remains part of that workspace.

The archive carries the disabled catalog, current UTF-8 `SKILL.md` files and local market history. It omits original package ZIPs, helper scripts, temporary files, unrelated private profile files and per-agent market history. The catalog limit is 1 MiB and 256 published skills. Each instruction file can contain up to 256 KiB. Each history file can contain up to five earlier revisions and occupy up to 8 MiB. The general archive limits also apply.

Export and restore check catalog membership, package origins, revision hashes and the source directory identity. Both current and historical instructions must pass the native package parser and scanner. A blocked or timed-out scan stops the transfer. Reserved built-in names must refer to a supported packaged skill. If the versions match, the text must match the packaged copy. Scanning cannot certify that instructions are safe.

Restore rebinds history to the destination path in private staging. It leaves the original pool unchanged. Shared entries remain disabled even for a trusted restore. No transfer installs, distributes or runs a skill. Restricted restore also disables installed workspace copies. Moving a profile changes its identity, so a sync to an existing agent copy can report an ownership conflict. Inspect the restored source, review the target and confirm any rollback, installation or activation separately.

## Review an upstream Python profile

```sh
dotnet run --project src/QwenPaw.Cli -- profile preview ./python-profile
dotnet run --project src/QwenPaw.Cli -- profile migrate ./python-profile ./migrated "$REVIEWED_FINGERPRINT"
```

Preview accepts an upstream directory containing `config.json` and `workspaces`, an extracted upstream backup's data directory, or one agent workspace. It returns an agent-by-agent file list, component counts, warnings and a fingerprint. Review the listed source documents, skills and schedules. Pass that exact fingerprint to migrate. If selected files change, migration fails before publishing the profile. Both operations stage private copies, leaving source files and SQLite sidecars untouched.

- Agent names and descriptions, standard Markdown documents, memory notes, digests and custom `SKILL.md` instructions migrate into isolated native workspaces. Skill scripts, provider credentials, external project paths, plugin code, channel credentials and MCP configuration are omitted. Each agent starts with the local model, tools and shell access disabled. Imported custom skills remain disabled.
- Recurring cron jobs and one-time schedules with optional day repeats migrate paused. External delivery settings are omitted. Text reminders become paused prompt drafts and need review before activation. Invalid schedules and unsupported content generate warnings.
- The [storage importer](../QwenPaw.Storage/README.md) reads registered conversations, current transcript databases and legacy Scroll history. If different agents reused a chat ID, migration assigns a fresh native ID and updates local parent links. Original transcript storage identities remain scoped to the agent.
- An installed `plugins/agent-kanban/data/issues.json` board or the source layout under `plugins/apps` migrates with known assignments. In-progress work returns to the queue on hold. Missing agents are unassigned. No old task executes.
- Each complete `.qwenpaw/missions/mission-*/` inside a selected workspace becomes a new chat awaiting plan confirmation. Migration keeps the objective, stories, acceptance criteria, bounded iteration limits and textual verification guidance. It discards commands, external project paths, prior pass claims and execution state.
- For a single-agent profile, `creator-runtime/<project>/project.json` supplies the Creator name, brief and mode. Media, timelines and runtime configuration remain upstream. Multi-agent profiles receive a warning because upstream Creator projects lack an agent owner. The external Python Data engine and connection settings stay upstream. Import a local CSV or SQLite export into the native analysis workspace separately.

Preview and migration report `KanbanCards`, `Missions`, `CreatorProjects` and `ScrollSettings`. Mission chats count toward the owning agent’s chat total. New profiles start with no persona document selection, automatic memory or onboarding. Review the imported documents before selecting any for model context.

For each agent, review `ClearedMessages`, `ReplacedMessages` and `SuppressedLegacyGenerations`. The [conversation importer](../QwenPaw.Storage/README.md#transfer) follows the latest context reset. The preview counts omitted data without printing its contents. A chat cleared after its last turn opens empty even if an old Scroll database or JSON file has earlier messages. The final report totals the same counters across all agents.

If you migrated with an earlier version, generate a fresh preview and choose an empty destination. A repeated chat import skips chats already in the destination. It cannot remove messages copied by an older version.

### Resume saved Scroll context

An ordinary migration reopens the imported messages as live history. If you trust the workspace and its saved model summaries, choose **Settings → Local profile → Resume saved Scroll context on the next import**, then **Import a QwenPaw workspace**. The choice resets when you open the folder picker. The CLI accepts the same option on both steps.

```sh
qwenpaw profile preview ./python-profile --resume-scroll
qwenpaw profile migrate ./python-profile ./migrated "$REVIEWED_FINGERPRINT" --resume-scroll
```

Check `resumed_scroll_chats`, `resumed_scroll_summaries` and `skipped_scroll_checkpoints`. The preview contains counts and warnings. Applying it repeats the checks in a fresh staging directory. Changing the option, source files, committed SQLite pages or reconstructed checkpoints requires another review.

Recovery requires a registered chat, a matching live suffix and a current five-section summary. The session, owner and context generation must match. Older workspaces need the saved session JSON and its matching Scroll database. Every archived span is mapped to the inserted native rows. Global sequence numbers can include intervening rows from other chats. Missing numbers, a partial tool group, missing evidence, unsupported live content or any discrepancy between the live suffix and the saved messages prevent recovery. A chat with an unverifiable checkpoint keeps its full imported history live.

The native index uses the imported messages for its labels. The summary is checked against the saved background message, the archived range and the native summary rules. These checks cannot establish whether the statements are accurate. Review the **imported** summary in **Context** or with `qwenpaw --agent solo context reading` before using it with a model. Scroll treats it as background. Account access, tool permissions, previous tool acknowledgements and model token adjustments do not carry over. Imported tools and shell access start disabled.

For a current QPCE transcript, all evidence must come from the same database. The importer compares committed message blocks, Scroll history, tool IDs and outputs, the saved index and the live suffix. A model step can produce separate text, call and result messages. Each keeps its public ID and turn. The imported archive uses the corresponding native sequence numbers, including every row of a split step.

This path supports complete, unreplaced text turns and single or parallel tool exchanges in the initial generation. For parallel calls the model receives one invocation and a separate result for each call. The owner can still inspect the individual calls and receipts by their original public IDs. A reset, a missing journal entry, an ambiguous tool group or unsupported content leaves the visible history live. The importer never fills gaps with a separate legacy database. JSON-only histories and direct `import` into an existing agent also reopen from their visible messages. You can compact them after import.

### Try a migrated chat with Codex

The following optional example uses the portable CLI and the current Codex login. Replace `solo` and `reading` with the imported agent and chat IDs. Only use this with history you are willing to share with that account. The selected model can receive retained messages, summaries and recalled content. The native profile path isolates chat storage. Codex still uses its existing sign-in and allowance.

```sh
export QWENPAW_DOTNET_HOME="$PWD/migrated"
qwenpaw --agent solo models preset codex
qwenpaw --agent solo auth model codex status
qwenpaw --agent solo agents model codex
qwenpaw --agent solo context reading --json
```

After reviewing the agent’s tool settings, enable tools if you want to test recall. The agent setting persists for later chats. The final command limits this turn to Scroll.

```sh
qwenpaw --agent solo agents tools on
qwenpaw --agent solo chat --chat reading --scroll-only "Which book did we discuss first? Check the history."
```

### Review Scroll settings

`MigrationAgent.Scroll` shows the settings that will be saved for that agent. `ScrollSettings` counts those agents. The migration reads `running.light_context_config` in the workspace’s `agent.json`. If that file is missing, it uses `agents.running.light_context_config` from the root `config.json`, matching the [upstream profile loader](../../../src/qwenpaw/config/config.py). A partial agent file never inherits individual root fields. A legacy root containing just the context settings and no registry or workspace directories becomes the default agent. If the selected configuration has no light context section, the preview shows no Scroll settings and leaves the native defaults in place.

| Upstream setting | Reviewed behavior |
| --- | --- |
| `strategy` | `scroll` enables Scroll and continuation summaries with the local model. `native` or an external agent backend leaves both off. The upstream default is `scroll`. The native compression switch in `context_compact_config.enabled` does not turn off upstream Scroll. An explicit `scroll_config.generate_summaries` opt-out in an extended profile is respected. |
| `context_compact_config.compact_threshold_ratio` | Trigger from 0.1 to 0.9, default 0.8. |
| `context_compact_config.reserve_threshold_ratio` | Positive reserve up to 0.3, default 0.1. The [upstream builder](../../../src/qwenpaw/runtime/builder.py) caps this at trigger minus 0.000001. A warning accompanies any adjustment. |
| `scroll_config.summary_timeout_seconds` | Positive seconds up to 3,600, including fractions. Default 300. |
| `scroll_config.history_retention_days` | An integer from 0 through 36,500. Zero allows unlimited recall. An omitted value defaults to 30 days when migrating active Scroll and zero when disabled. Explicit windows also apply to manual recall. Migration keeps the original transcript rows regardless of age. |
| `tool_result_pruning_config.enabled` | Ordinary tool previews are on by default. An explicit `false` preserves full text until normal Scroll pressure handling applies. |
| `tool_result_pruning_config.pruning_recent_msg_max_bytes` | An integer from 1,000 through 4,000,000 bytes. Default 50,000. A disabled preview keeps the size for future use. |

Review the source, effective values and warnings before accepting the fingerprint. The fingerprint covers the staged configuration bytes and the per-agent mapping. Apply rereads and validates the sources. A change to either configuration file requires a new preview. Unsupported strategies and out-of-range values are rejected before publishing the profile. Correct the named field in a copy of the source and preview that copy.

Separate summary providers, Python recall, SQL, cross-agent recall, scripts and dialog archive writes stay off. Review [native Scroll](../QwenPaw.Scroll/README.md) before enabling more capabilities.

### Choose the legacy Scroll database

The importer reads `scroll_config.db_filename` from the same configuration as the other Scroll settings. Each agent resolves an inherited name inside its own workspace. The default is `history.db`. [Upstream path conventions](../../../src/qwenpaw/config/history_path.py) allow names such as `state/events.db`, `state\events.sqlite3` and `./archive//old history.sqlite`. Migration trims surrounding spaces, converts backslashes, and removes redundant separators and `.` components.

- A custom name must be a portable, workspace-relative path ending in `.db`, `.sqlite` or `.sqlite3`. The preview identifies the agent and source configuration. `MigrationAgent.Files` lists the selected database and any write-ahead log (`-wal`) using their actual workspace-relative names.
- A valid custom selection excludes the separate default database, even if the selected file is missing. A missing file produces a warning. Registered transcripts and sessions remain eligible. Current transcripts take precedence over matching legacy history.
- Absolute paths, home expansion, parent traversal, hidden or reserved workspace storage and credential-like names are rejected. The warning omits the rejected value and reports whether the standard `history.db` fallback is available.
- Symbolic links, reparse points, ambiguous spellings, orphan SQLite sidecars, an active rollback journal or an invalid selected database stop migration. Linux also checks for hard links. Close active writers and finish any necessary SQLite recovery before trying again.

Review the fingerprint again after changing the selection, database or WAL. The importer opens only private SQLite copies. It stages the selected database and WAL under the standard name for the storage importer and leaves the source files and shared-memory index (`-shm`) untouched. The path never becomes a native model setting.

The C# entry points are `ProfileArchive.Export`, `Verify`, `Restore`, `UpstreamMigration.Preview` and `Apply`. Run `dotnet test tests/QwenPaw.Portability.Tests -c Release` for offline round-trip and boundary tests.
