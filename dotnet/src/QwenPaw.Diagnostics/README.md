# Local diagnostics

`PawDoctor` inspects one native profile and the selected agent without starting a model, launching a process, connecting to a provider or repairing anything.

```csharp
using QwenPaw.Diagnostics;

var report = await PawDoctor.InspectAsync(profileRoot, agentId, chatId, cancellationToken);
Console.WriteLine(report.Format());
return report.Healthy ? 0 : 1;
```

Use the path overload before constructing a host to diagnose an absent, damaged or locked profile. A running desktop can use `InspectAsync(host, agentId, chatId, cancellationToken)` to include the host's custom local model selection. Both overloads accept an optional agent ID and chat ID. Omitting the agent selects the active agent or the first available agent, matching the host. An explicitly requested missing agent or a chat belonging to another agent produces an error.

`DoctorReport.Findings` contains stable codes, areas, status, a short message and an optional action. `Healthy` means no errors. Review `Warnings` and `Skipped` before drawing conclusions about features that depend on local binaries, permissions or external services. The same redacted findings are available through `Format()` and JSON serialization. They contain fixed text and counts. No paths, model names, accounts, credentials, command arguments, chat text, job output or exception details are returned.

## What is checked

| Area | Local evidence |
| --- | --- |
| Profile and storage | Directory access, Unix owner permissions, available space, database version, expected tables, SQLite quick checks and foreign keys for history and inbox |
| Workspace | Agent directory, basic protection settings, effective shell enablement and the presence and size of selected persona documents |
| Skills | Manifest shape, custom skill documents, names, front matter and review digests for enabled custom skills |
| Models | Effective chat or agent provider, fallback, generation controls, context limits, model file presence, login binding and required credential variable presence |
| Schedules | Stored cron rules, time zones, job ownership, heartbeat and memory configuration, overdue jobs and recent failures |
| MCP | Saved transport definitions, local executable metadata, endpoint restrictions and credential configuration |
| Scroll | Thresholds, recall availability, cross-agent access, summary provider and optional chat index, summary and history boundaries |

The checker reads metadata for selected persona files and leaves their contents private. It reads skill manifests and custom skill definitions for validation. It does not evaluate scripts or run a skill. Account checks compare stored public metadata and never decrypt or refresh saved tokens. Credential checks use only the configured variable's presence and format. No browser, connection, command or live inference test is performed.

## Consistency and limits

Closed SQLite databases are read with immutable, read-only connections. This avoids creating WAL files or shared-memory indexes. When committed changes are still in a WAL, the checker stages the database and WAL in a private temporary directory outside the profile. SQLite reconstructs its index there. The copy is deleted when inspection finishes or is cancelled. No scheduler lease is taken and pending jobs are left untouched.

The checker warns when a reliable snapshot cannot be obtained, when a rollback journal is present or when the database and WAL exceed 512 MiB together. It bounds SQLite work and accepts up to 8 MiB of schedule state, 4,096 jobs, 256 connectors and 256 custom skill folders per agent. A changing profile can be checked again after closing other hosts. File permissions are inferred from metadata without creating a test file. These checks do not prove that the operating system will allow a later write or that an external service is available.

The offline test suite uses disposable profiles. It covers byte and timestamp preservation for closed and active profiles, an orphaned WAL, concurrent readers, malformed input, disabled tools, link rejection, selected-agent isolation and redaction.
