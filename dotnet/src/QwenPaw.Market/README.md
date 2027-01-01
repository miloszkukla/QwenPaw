# QwenPaw.Market

`SkillMarket` handles local skill import, public catalog discovery and reviewed updates for one `WorkspaceService`. It shares the workspace's skill manifest and activation rules. No provider, package script or model call runs when the service is constructed.

## Review and installation

1. Construct `new SkillMarket(workspace)` for local use. Call `ListInstalled(query)` to search names and descriptions of bundled, authored and imported skills. Only rows with `Managed` can be updated or removed through the market.
2. Use `PreviewMarkdown(markdown)`, `PreviewArchive(bytes)` or `await PreviewArchiveAsync(path, cancellationToken)`. Supply a path only from a trusted local file picker. An HTTP or model integration should send uploaded bytes. Preview creates no workspace files.
3. Display `SkillPreview.Markdown`, `Files`, `Warnings`, `Scan`, `Source`, `Slug`, `Version`, `Sha256` and `ChecksumVerified`. Treat the instructions as untrusted text. Do not fetch embedded resources or display active HTML. Keep the immutable preview object for confirmation.
4. After the user's decision, pass that same preview to `Install(preview)` or, when `IsUpdate` is true, `Update(preview)`. Each operation leaves the skill disabled. Activation is a separate, explicit `workspace.SetSkillEnabled(name, true)` action after reviewing the installed content.
5. To remove a skill, show `PreviewRemoval(installed.Name)` and pass that exact decision to `Uninstall(preview)` after confirmation. The existing `Remove(installed.Name, installed.Revision)` also checks the revision. Both preserve unrelated files. Reopen a preview if the package changed during review. A local edit invalidates activation and protects the edited file from replacement and market removal. Use the workspace editor to manage locally authored content.

The package identity and original hashes are stored under the skill's `package` entry in `skill.json`. Updates require the same publisher, source, declared name and installed revision. Numeric version downgrades are rejected. The preview warns about changed content at the same version or incomparable version labels. A workspace revision covers the package identity and bytes as well as installed text. Participating market hosts serialize mutations with a per-workspace mutex. Avoid simultaneous edits by independent applications.

## Scanner and review

The build embeds all 42 signatures from the upstream skill scanner. Only those trusted resources supply expressions. No downloaded YAML or executable is loaded as configuration. The scanner checks local Markdown, fetched instructions, references and skipped archive members. It checks executable headers, rejects hidden paths, and flags nested archives and unrecognized binary members. Known binary media receives header and size checks. Media is never decoded or installed. Markdown can contain code, so applicable script checks also run on instructions. High and critical findings cannot be suppressed by placeholder text, a matching checksum or a prior review.

Use `SkillMarket.ScanMarkdown(text)` for a standalone review and `market.ScanInstalled(name)` before activating existing content. `SkillScanReport.Findings` includes the upstream rule ID, file, one-based line number, severity, explanation and remediation. The report omits matched values. The separately displayed Markdown may contain sensitive text. Keep it local. `Scan.Blocked` prevents installation, update and rollback on high or critical findings. An invalid archive, detected workspace credential, invalid metadata, timeout or excessive number of findings can reject preview itself. Lower-severity signals still need review. Pattern matching can miss unsafe behavior or flag benign examples.

## Updates and rollback

Use `await market.PreviewUpdateAsync(installed.Name, selectedItem, cancellationToken)` to check the selected catalog and publisher before a fetch. A change to the installed revision during the request invalidates the response. `Update(preview)` checks again at confirmation. Run synchronous scanning and mutating calls away from the Avalonia UI thread.

```csharp
var revisions = market.History(name);
var review = market.PreviewRollback(name, selectedRevision);
// Display the instructions and findings, then require a fresh user decision.
if (confirmed && !review.Scan.Blocked)
    market.Rollback(review);
```

Previous instructions and their provenance are saved before updates, rollback and removal. `History(name)` returns up to five earlier revisions, newest first. A removed package can be restored by name and revision if the name and directory are still available. A leftover directory with user files blocks restoration. Use `Rollback` for every `IsRollback` preview, including a removed package with `IsUpdate == false`. Restored content is rescanned and starts disabled. Rollback uses saved instructions, including appended references. It never redownloads a ZIP or claims a fresh catalog checksum verification.

Private history lives below `.qwenpaw/market-v1` in the workspace. It stays out of guarded workspace reads, search, isolated shell snapshots, file checkpoints and portable profile exports. The files are local, unencrypted JSON. A separately approved, non-isolated shell has the operating-system user's access. Protect the profile from untrusted local writers. A revision digest detects changes and does not authenticate a publisher or a local administrator. Malformed or mismatched history blocks mutation to preserve the installed package.

## Optional online catalogs

Use a dedicated client created by `SkillMarket.CreateCatalogClient()` and dispose it with the host. Pass it to `new SkillMarket(workspace, client)` only when online access is enabled. A custom transport, for example an offline test handler, must also prevent redirects and avoid credentials, authentication handlers and cookies.

- `SkillMarket.Providers` lists QwenPaw, ModelScope and ClawHub. `SkillMarket.Categories` exposes the 13 English and Chinese category tabs. The Aliyun provider requires its own authenticated SDK and is outside this public catalog client.
- `await market.SearchAsync(query, source, page, limit, category, language, cancellationToken)` returns `Results`, `HasMore` and a nullable `Total`. Pages start at one with a limit of 1–50. The service maps native categories and falls back to localized search terms. An `UpdateAvailable` result is a hint from a newer numeric version or a changed checksum.
- `await market.PreviewAsync(item, cancellationToken)` fetches only the selected entry. QwenPaw and ModelScope use ZIP archives. ClawHub fetches the owner-qualified SKILL.md and warns that other files are unavailable. Requests use fixed HTTPS origins and validated identifiers. Display links cannot change a download target. A supplied catalog SHA-256 must match. A matching checksum does not authenticate the publisher.

## Package limits

ZIP input and declared expansion each have an 8 MiB limit with up to 256 entries. Every regular member is read within its declared size and checked against its ZIP CRC. The scanner limits individual analyses to 5 MiB, 256 findings per package, a 150 ms expression timeout and a 15 second package budget. The first timeout per package restarts the entire affected rule within that same budget. A second timeout stops inspection and blocks installation. A bundle needs exactly one UTF-8 SKILL.md, at its root or inside a single wrapper directory. The descriptor needs a simple front matter name and description followed by an instruction body. Version is optional. Paths with links, hidden or private components, aliases, traversal or direction controls are rejected. Credential checks are heuristic. Review the content even when no warning is shown.

Text under `docs/` and `references/` with a .md or .txt extension is appended under labeled headings in the reviewed Markdown. The combined UTF-8 limit is 256 KiB. No archive member is extracted to disk. Other files appear as skipped entries in the preview. Instructions requiring external scripts, applications or assets may need adaptation.

## Offline verification

Run `dotnet test dotnet/tests/QwenPaw.Market.Tests -c Release` from the repository root. Tests use temporary workspaces, synthetic archives and in-memory HTTP handlers. They do not contact production catalogs.
