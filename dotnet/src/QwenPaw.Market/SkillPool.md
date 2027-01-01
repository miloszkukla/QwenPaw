# Shared skill catalog

`new SkillPool(profileRoot)` opens the local catalog for a single native profile. It creates a private storage directory at `.qwenpaw/skill-pool-v1` inside the profile if necessary. Only an owner-facing host should use it. Run the synchronous calls off the Avalonia UI thread. The catalog has no network client, timers, file watchers, script runner or automatic synchronization.

## Review a change

1. Use `pool.List(query)` to search saved names and descriptions. `pool.Inspect(name)` returns the published Markdown, version, revision and a fresh scan. Treat all instructions as untrusted text. Display them without active HTML, external links or embedded resource loading.
2. Use `PreviewSave(markdown)` to propose a new skill. For an edit, pass the current `Inspect(name).Revision` as the second argument. Omitting that argument allows creation only. A changed name needs a separate creation and removal decision.
3. Use `PreviewArchive(zipBytes, expectedRevision)` for a selected local ZIP, or `PreviewUpload(new SkillPoolTarget(agentId, workspace), name, expectedRevision)` for instructions from an explicitly selected agent. The upload checks both source content and activation at confirmation. It never imports permissions or tool configuration.
4. Display the returned `SkillPoolReview`, especially `Markdown`, `Files`, `Warnings`, `Scan.Findings`, `Version`, `ExpectedRevision` and `Revision`. Confirm with `pool.Save(review)` only after a user decision. High or critical findings block saving. Modifying the catalog does not change installed agent copies.
5. To remove an entry, show the current `Inspect(name)` result and pass that exact object to `pool.Remove(inspected)`. Use `History(name)` and `PreviewRollback(name, oldRevision, currentRevision)` to review and save a past version. Omit the current revision when restoring an absent entry. The catalog keeps up to five earlier revisions.

The [market package rules](README.md) apply. A skill needs UTF-8 Markdown with a front matter name and description, a nonempty body and an optional version. Combined instructions have a 256 KiB limit. ZIP content is scanned in memory. Only the descriptor and eligible Markdown or text references become instructions. Skipped files are never installed. Pattern scanning cannot establish that a skill is safe.

## Select recipients

Resolve each selected agent through the owning profile and use its current `WorkspaceService`. The catalog validates the agent ID and the native `workspaces/<sha256-of-agent-id>` path. The host checks agent membership and permissions. One review accepts 1 through 64 distinct agents. There is no implicit all-agents target.

```csharp
var source = pool.Inspect(name);
var recipients = selectedIds.Select(id => new SkillPoolTarget(id, host.Workspace(id)));
var review = pool.PreviewSync(source, recipients, token);
// Display source.Markdown, source.Scan and review.Targets, then ask for confirmation.
if (confirmed)
{
    var outcomes = pool.Sync(review, token);
    // Display the result for each agent.
}
```

| Preview or result | Meaning |
| --- | --- |
| `Install` or `Update` | Proposed change. The row shows the old revision and activation state, if any. |
| `Unchanged` | The agent has the same instructions and version from this profile. Its activation stays as chosen. |
| `Conflict` | An unrelated installation, local edit, newer version, protected path or occupied directory prevents replacement. |
| `Stale` | The target changed after review. Inspect it again. |
| `Failed` | A workspace could not be verified or written. Inspect it separately. |
| `Installed` or `Updated` | The new revision is disabled. A separate local review and explicit activation are required for each agent. |

An altered source invalidates the batch. A stale or conflicting destination leaves the other reviewed destinations eligible. Cancellation is checked between agents. Completed copies stay in place. Refresh before retrying. Each installed copy uses local market history. Its package hash covers the profile identity, skill name, version and instruction digest. An independently installed package with matching text does not qualify for replacement. Moving the profile changes its scope.

## Review across processes

Use the stable `Fingerprint` on a proposal, inspected entry or sync review. A CLI should recreate the same review from the current source and current selected workspaces, compare the complete fingerprint with the one the user accepted, and stop on a mismatch. Never deserialize a proposed operation as authority. Repeat that check in the desktop if an agent or workspace policy could have changed since preview.

The fingerprint covers the operation, profile, source package and history generation. A sync fingerprint also binds the exact agent set, actions, current package revisions, text digests, activation states and available history. The installed `Revision` remains stable for unchanged package content. A review fingerprint changes after removal and reinstallation even when the previous package revision returns.

## Packaged skills

`ListBuiltIns("en")` and `ListBuiltIns("zh")` show packaged versions, installation status, update availability and blocks. Select `PreviewBuiltIn(name, language)` for an initial review. For an explicit refresh pass the current pool revision as the third argument. Save the reviewed change, then start a separate sync for selected recipients. Names such as `builtin-en-make_plan` reserve a language-specific copy. The runtime's bundled original remains read-only. Entries requiring separate license files, packaged scripts or unsupported instructions are unavailable through the pool.

## Local limits

The pool and its revision history contain unencrypted local instructions. Protect the profile from untrusted writers. A full native profile export includes the disabled catalog and revision history. Exports of selected agents omit the shared pool. Keep backup archives private. A profile-scoped digest detects changes but cannot authenticate a local administrator. The service uses the marketplace's cooperative locks and workspace protections. Keep competing external filesystem editors closed during changes.

Run `dotnet test dotnet/tests/QwenPaw.Market.Tests -c Release` from the repository root. Tests use synthetic workspaces, local archives, packaged resources and a second .NET test process.
