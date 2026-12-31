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

Preview and migration report `KanbanCards`, `Missions` and `CreatorProjects`. Mission chats count toward the owning agent’s chat total. New profiles start with no persona document selection, automatic memory or onboarding. Review the imported documents before selecting any for model context.

The C# entry points are `ProfileArchive.Export`, `Verify`, `Restore`, `UpstreamMigration.Preview` and `Apply`. Run `dotnet test tests/QwenPaw.Portability.Tests -c Release` for offline round-trip and boundary tests.
