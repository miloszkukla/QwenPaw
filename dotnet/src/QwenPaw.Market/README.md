# QwenPaw.Market

`SkillMarket` handles local skill import, public catalog discovery and reviewed updates for one `WorkspaceService`. It shares the workspace's skill manifest and activation rules. No provider, package script or model call runs when the service is constructed.

## Review and installation

1. Construct `new SkillMarket(workspace)` for local use. Call `ListInstalled(query)` to search names and descriptions of bundled, authored and imported skills. Only rows with `Managed` can be updated or removed through the market.
2. Use `PreviewMarkdown(markdown)`, `PreviewArchive(bytes)` or `await PreviewArchiveAsync(path, cancellationToken)`. Supply a path only from a trusted local file picker. An HTTP or model integration should send uploaded bytes. Preview creates no workspace files.
3. Display `SkillPreview.Markdown`, `Files`, `Warnings`, `Source`, `Slug`, `Version` and `Sha256`. Treat the instructions as untrusted text. Do not fetch embedded resources or display active HTML. Keep the immutable preview object for confirmation.
4. After the user's decision, pass that same preview to `Install(preview)` or, when `IsUpdate` is true, `Update(preview)`. Each operation leaves the skill disabled. Activation is a separate, explicit `workspace.SetSkillEnabled(name, true)` action after reviewing the installed content.
5. For removal, use `Remove(installed.Name, installed.Revision)`. This leaves unrelated files intact. Reopen a preview if the package changed during review. A local edit invalidates activation and protects the edited file from replacement and market removal. Use the workspace editor to manage locally authored content.

The package identity and original hashes are stored under the skill's `package` entry in `skill.json`. Updates require the same publisher, source, declared name and installed revision. Numeric version downgrades are rejected. The preview warns about changed content at the same version or incomparable version labels. A workspace revision covers the package identity and bytes as well as installed text. Writes are serialized within the process. Use a single host per writable workspace.

## Optional online catalogs

Use a dedicated client created by `SkillMarket.CreateCatalogClient()` and dispose it with the host. Pass it to `new SkillMarket(workspace, client)` only when online access is enabled. A custom transport, for example an offline test handler, must also prevent redirects and avoid credentials, authentication handlers and cookies.

- `SkillMarket.Providers` lists QwenPaw, ModelScope and ClawHub. `SkillMarket.Categories` exposes the 13 English and Chinese category tabs. The Aliyun provider requires its own authenticated SDK and is outside this public catalog client.
- `await market.SearchAsync(query, source, page, limit, category, language, cancellationToken)` returns `Results`, `HasMore` and a nullable `Total`. Pages start at one with a limit of 1–50. The service maps native categories and falls back to localized search terms. An `UpdateAvailable` result is a hint from a newer numeric version or a changed checksum.
- `await market.PreviewAsync(item, cancellationToken)` fetches only the selected entry. QwenPaw and ModelScope use ZIP archives. ClawHub fetches the owner-qualified SKILL.md and warns that other files are unavailable. Requests use fixed HTTPS origins and validated identifiers. Display links cannot change a download target. A supplied catalog SHA-256 must match. A matching checksum does not authenticate the publisher.

## Package limits

ZIP input and declared expansion each have an 8 MiB limit with up to 256 entries. A bundle needs exactly one UTF-8 SKILL.md, at its root or inside a single wrapper directory. The descriptor needs a simple front matter name and description followed by an instruction body. Version is optional. Paths with links, hidden or private components, aliases, traversal or direction controls are rejected. Credential checks are heuristic. Review the content even when no warning is shown.

Text under `docs/` and `references/` with a .md or .txt extension is appended under labeled headings in the reviewed Markdown. The combined UTF-8 limit is 256 KiB. No archive member is extracted to disk. Other files appear as skipped entries in the preview. Instructions requiring external scripts, applications or assets may need adaptation.

## Offline verification

Run `dotnet test dotnet/tests/QwenPaw.Market.Tests -c Release` from the repository root. Tests use temporary workspaces, synthetic archives and in-memory HTTP handlers. They do not contact production catalogs.
